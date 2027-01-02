using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Titanium.Web.Proxy.RpsLoadProbe;

internal enum ProbeMode
{
    ReverseHttp1,
    BareReverseHttp1,
    NginxReverseHttp1,
    YarpReverseHttp1,
    HttpsMitm,
    /// <summary>Explicit intercepting proxy: cleartext client → cleartext HTTP/1 origin.</summary>
    HttpMitm,
    ReverseHttp1Mitm,
    ReverseHttp1Tls,
    /// <summary>Client HTTP/1 plain → HTTPS HTTP/1 origin (outbound TLS only).</summary>
    ReverseHttp1ToHttps,
    BareReverseHttp1Tls,
    NginxReverseHttp1Tls,
    /// <summary>Native reverse: cleartext HTTP/1 → HTTPS HTTP/1 (<c>proxy_ssl</c>).</summary>
    NginxReverseHttp1ToHttps,
    /// <summary>Native reverse: TLS HTTP/1 → HTTPS HTTP/1 (dual TLS; <c>proxy_ssl</c>).</summary>
    NginxReverseHttp1TlsToHttps,
    YarpReverseHttp1Tls,
    YarpReverseHttp1ToHttps,
    ReverseHttp2,
    /// <summary>TWP client TLS+h2 → ForwardCleartext H2→H1 bridge → cleartext HTTP/1 origin.</summary>
    ReverseHttp2Cleartext,
    /// <summary>TWP client TLS+h2 → ForwardCleartext prior-knowledge h2c → cleartext HTTP/2 origin.</summary>
    ReverseHttp2ToH2c,
    /// <summary>Client prior-knowledge h2c → HTTPS origin ALPN h2.</summary>
    ReverseH2c,
    /// <summary>Client prior-knowledge h2c → cleartext HTTP/2 origin.</summary>
    ReverseH2cToH2c,
    /// <summary>Client prior-knowledge h2c → H2→H1 bridge → cleartext HTTP/1.</summary>
    ReverseH2cToH1,
    /// <summary>Client prior-knowledge h2c → H2→H3 bridge → QUIC/h3.</summary>
    ReverseH2cToH3,
    NginxReverseHttp2,
    /// <summary>Native reverse: client TLS+h2 → HTTPS HTTP/1 (<c>proxy_ssl</c>).</summary>
    NginxReverseHttp2ToHttpsHttp1,
    /// <summary>Native reverse: client TLS+h2 → HTTPS/h2 gRPC origin via <c>grpc_pass</c>.</summary>
    NginxReverseGrpc,
    /// <summary>Native reverse: client QUIC/h3 → cleartext HTTP/1. Requires nginx <c>http_v3_module</c>.</summary>
    NginxReverseHttp3Cleartext,
    /// <summary>Native reverse: client QUIC/h3 → HTTPS HTTP/1 (<c>proxy_ssl</c>). Requires <c>http_v3_module</c>.</summary>
    NginxReverseHttp3ToHttpsHttp1,
    /// <summary>HAProxy Community/GPL reverse: cleartext HTTP/1 → cleartext HTTP/1. Linux/macOS only.</summary>
    HaproxyReverseHttp1,
    /// <summary>HAProxy: TLS HTTP/1 → cleartext HTTP/1.</summary>
    HaproxyReverseHttp1Tls,
    /// <summary>HAProxy: cleartext HTTP/1 → HTTPS HTTP/1.</summary>
    HaproxyReverseHttp1ToHttps,
    /// <summary>HAProxy: TLS HTTP/1 → HTTPS HTTP/1 (dual TLS).</summary>
    HaproxyReverseHttp1TlsToHttps,
    /// <summary>HAProxy: client TLS+h2 → cleartext HTTP/1.</summary>
    HaproxyReverseHttp2,
    /// <summary>HAProxy: client TLS+h2 → HTTPS HTTP/1.</summary>
    HaproxyReverseHttp2ToHttpsHttp1,
    /// <summary>HAProxy: client QUIC/h3 → cleartext HTTP/1. Requires <c>USE_QUIC</c>.</summary>
    HaproxyReverseHttp3Cleartext,
    /// <summary>HAProxy: client QUIC/h3 → HTTPS HTTP/1. Requires <c>USE_QUIC</c>.</summary>
    HaproxyReverseHttp3ToHttpsHttp1,
    /// <summary>Envoy reverse: cleartext HTTP/1 → cleartext HTTP/1. Linux/macOS only.</summary>
    EnvoyReverseHttp1,
    /// <summary>Envoy: TLS HTTP/1 → cleartext HTTP/1.</summary>
    EnvoyReverseHttp1Tls,
    /// <summary>Envoy: cleartext HTTP/1 → HTTPS HTTP/1.</summary>
    EnvoyReverseHttp1ToHttps,
    /// <summary>Envoy: TLS HTTP/1 → HTTPS HTTP/1 (dual TLS).</summary>
    EnvoyReverseHttp1TlsToHttps,
    /// <summary>Envoy: client TLS+h2 → cleartext HTTP/1.</summary>
    EnvoyReverseHttp2,
    /// <summary>Envoy: client TLS+h2 → HTTPS HTTP/1.</summary>
    EnvoyReverseHttp2ToHttpsHttp1,
    /// <summary>Envoy: client QUIC/h3 → cleartext HTTP/1.</summary>
    EnvoyReverseHttp3Cleartext,
    /// <summary>Envoy: client QUIC/h3 → HTTPS HTTP/1.</summary>
    EnvoyReverseHttp3ToHttpsHttp1,
    NginxReverseH2cToH1,
    NginxReverseH2cToHttps,
    HaproxyReverseHttp1PlainToH2c,
    HaproxyReverseHttp1PlainToHttp2,
    HaproxyReverseHttp1PlainToHttp3,
    HaproxyReverseHttp1ToH2c,
    HaproxyReverseHttp11ToHttp2,
    HaproxyReverseHttp1ToHttp3,
    HaproxyReverseH2cToH1,
    HaproxyReverseH2cToHttps,
    HaproxyReverseH2cToH2c,
    HaproxyReverseH2c,
    HaproxyReverseH2cToH3,
    HaproxyReverseHttp2ToH2c,
    HaproxyReverseHttp2ToHttps,
    HaproxyReverseHttp2ToHttp3,
    HaproxyReverseHttp3ToH2c,
    HaproxyReverseHttp3ToHttp2,
    HaproxyReverseHttp3ToHttp3,
    EnvoyReverseHttp1PlainToH2c,
    EnvoyReverseHttp1PlainToHttp2,
    EnvoyReverseHttp1PlainToHttp3,
    EnvoyReverseHttp1ToH2c,
    EnvoyReverseHttp11ToHttp2,
    EnvoyReverseHttp1ToHttp3,
    EnvoyReverseH2cToH1,
    EnvoyReverseH2cToHttps,
    EnvoyReverseH2cToH2c,
    EnvoyReverseH2c,
    EnvoyReverseH2cToH3,
    EnvoyReverseHttp2ToH2c,
    EnvoyReverseHttp2ToHttps,
    EnvoyReverseHttp2ToHttp3,
    EnvoyReverseHttp3ToH2c,
    EnvoyReverseHttp3ToHttp2,
    EnvoyReverseHttp3ToHttp3,
    PingoraReverseHttp1,
    PingoraReverseHttp1Tls,
    PingoraReverseHttp1ToHttps,
    PingoraReverseHttp1TlsToHttps,
    PingoraReverseHttp2,
    PingoraReverseHttp2ToHttpsHttp1,
    PingoraReverseHttp1PlainToH2c,
    PingoraReverseHttp1PlainToHttp2,
    PingoraReverseHttp1ToH2c,
    PingoraReverseHttp11ToHttp2,
    PingoraReverseH2cToH1,
    PingoraReverseH2cToHttps,
    PingoraReverseH2cToH2c,
    PingoraReverseH2c,
    PingoraReverseHttp2ToH2c,
    PingoraReverseHttp2ToHttps,
    /// <summary>Managed reverse peer client TLS+h2 → cleartext HTTP/1 origin (native reverse peer parity).</summary>
    YarpReverseHttp2,
    YarpReverseHttp2ToH2c,
    YarpReverseH2c,
    YarpReverseH2cToH2c,
    YarpReverseH2cToH1,
    YarpReverseH2cToH3,
    ReverseHttp3,
    /// <summary>TWP QUIC/h3 terminate → ForwardCleartext → cleartext HTTP/1 origin.</summary>
    ReverseHttp3Cleartext,
    /// <summary>Managed reverse peer HTTP/3 terminate → cleartext HTTP/1. Client uses quic-http3 (matched with TWP).</summary>
    YarpReverseHttp3Cleartext,
    /// <summary>Client H1 TLS → H1→H2 bridge → origin HTTPS h2.</summary>
    ReverseHttp11ToHttp2,
    YarpReverseHttp11ToHttp2,
    /// <summary>Client H1 TLS → H1→H3 bridge → origin QUIC/h3.</summary>
    ReverseHttp1ToHttp3,
    YarpReverseHttp1ToHttp3,
    /// <summary>Client H2 TLS → H2→H3 cold bridge → origin QUIC/h3.</summary>
    ReverseHttp2ToHttp3,
    YarpReverseHttp2ToHttp3,
    /// <summary>Client H3 → H3→H2 bridge → origin HTTPS h2.</summary>
    ReverseHttp3ToHttp2,
    YarpReverseHttp3ToHttp2,
    /// <summary>Client H3 → H3→H2 bridge → cleartext HTTP/2 (h2c).</summary>
    ReverseHttp3ToH2c,
    YarpReverseHttp3ToH2c,
    /// <summary>Client H1 TLS → H1→H2 bridge → cleartext HTTP/2 (h2c).</summary>
    ReverseHttp1ToH2c,
    YarpReverseHttp1ToH2c,
    /// <summary>Client H1 plain → H1→H2 bridge → cleartext HTTP/2 (h2c).</summary>
    ReverseHttp1PlainToH2c,
    YarpReverseHttp1PlainToH2c,
    /// <summary>Client H1 plain → H1→H2 bridge → origin HTTPS h2.</summary>
    ReverseHttp1PlainToHttp2,
    YarpReverseHttp1PlainToHttp2,
    /// <summary>Client H1 plain → H1→H3 bridge → origin QUIC/h3.</summary>
    ReverseHttp1PlainToHttp3,
    YarpReverseHttp1PlainToHttp3,
    /// <summary>Client prior-knowledge h2c → H2→H1 bridge → origin HTTPS HTTP/1.</summary>
    ReverseH2cToHttps,
    YarpReverseH2cToHttps,
    /// <summary>Managed reverse peer H1 TLS → HTTPS HTTP/1 (dual-crypto peer of reverse-http1-mitm).</summary>
    YarpReverseHttp1TlsToHttps,
    /// <summary>Managed reverse peer H2 TLS → HTTPS HTTP/1 (dual-crypto peer of mitm-http2-to-http1).</summary>
    YarpReverseHttp2ToHttpsHttp1,
    /// <summary>Managed reverse peer H3 → HTTPS HTTP/1 (dual-crypto peer of mitm-http3-to-http1).</summary>
    YarpReverseHttp3ToHttpsHttp1,
    /// <summary>Managed reverse peer client H3 → origin HTTP/3.</summary>
    YarpReverseHttp3ToHttp3,
    /// <summary>Client H2 TLS → H2→H1 bridge → origin HTTPS HTTP/1 (MITM, both sides TLS).</summary>
    MitmHttp2ToHttp1,
    /// <summary>Client H3 QUIC → bridge → origin HTTPS HTTP/1 (MITM, both sides crypto).</summary>
    MitmHttp3ToHttp1,
    ExplicitHttp1Multi,
    ExplicitHttp2Multi,
    Compare,
    CompareHttp2,
    CompareTls,
    /// <summary>Fair TLS-terminate compare: H1 TLS, H2→H1 cleartext, H3→H1 cleartext vs native reverse peer where available.</summary>
    CompareTerminate,
    /// <summary>
    /// Same-protocol matrix: H1 cleartext, H1 TLS terminate, H2 MITM, H3 MITM (+ native reverse peer where comparable).
    /// </summary>
    CompareSame,
    /// <summary>All implemented cross-version bridges under load (no native reverse peer).</summary>
    CompareBridges,
    /// <summary>H3→H1 cleartext only: TWP + YARP (+ nginx when http_v3_module).</summary>
    CompareHttp3Cleartext,
    /// <summary>
    /// Quick smoke for nginx <c>proxy_ssl</c> HTTPS-origin peers (H1 plain/TLS, H2 TLS, H3→HTTPS H1).
    /// </summary>
    CompareNginxHttps,
    /// <summary>
    /// HAProxy smoke: terminate-to-H1 plus remainder 5×5 wires (repeats=1). Windows skips (no port).
    /// </summary>
    CompareHaproxySmoke,
    /// <summary>
    /// Envoy smoke: terminate-to-H1 plus remainder 5×5 wires (repeats=1). Windows skips (no port).
    /// </summary>
    CompareEnvoySmoke,
    /// <summary>
    /// Pingora smoke: terminate-to-H1 plus non-H3 remainder wires (repeats=1). Skips when no binary.
    /// </summary>
    ComparePingoraSmoke,
    /// <summary>
    /// True MITM 5×5: same Client×Origin wires as reverse, but TWP_RPS_HTTP_INTERCEPTION=1
    /// (no-op BeforeRequest/BeforeResponse = lite finish possible). TWP-only; plus explicit CONNECT.
    /// compare-mitm / compare-product also append mutate (full-session) twins.
    /// </summary>
    CompareMitm,
    /// <summary>
    /// Full 5×5 Client×Origin reverse matrix: all TWP + YARP pairs for
    /// {H1·plain, H1·TLS, H2·plain, H2·TLS, H3·QUIC}².
    /// </summary>
    CompareMatrix,
    /// <summary>
    /// Same-job product refresh: <see cref="CompareMatrix"/> reverse peers + <see cref="CompareMitm"/> TWP.
    /// </summary>
    CompareProduct,
    /// <summary>
    /// Fast smoke of arms required by <c>validate-compare-product-gates.ps1</c> (Lite+Full+Reverse
    /// gate pairs + YARP H3 peers). Use on a single OS to verify CSV + gate step before a long
    /// <see cref="CompareProduct"/> run finishes.
    /// </summary>
    CompareProductSmoke,
    /// <summary>PR2 local spot gate: MITM Full÷Reverse + reverse TWP÷YARP pairs @ c=64.</summary>
    CompareSpot,
    /// <summary>TWP vs bare C# reverse vs native reverse peer on the three Linux native-winning reverse rows.</summary>
    CompareCeiling,
    /// <summary>Heavier reverse GET bodies (64 KiB / 256 KiB) vs native reverse peer where possible.</summary>
    CompareBodies,
    /// <summary>POST 64 KiB request+response reverse vs native reverse peer where possible.</summary>
    ComparePost,
    /// <summary>64 KiB GET under userspace delay/loss (H2/H3 conditions) vs native reverse peer where possible.</summary>
    CompareLossy,
    /// <summary>H1 TLS terminate cost: keep-alive tiny, new-connection tiny, keep-alive 256 KiB.</summary>
    CompareTlsCost,
    /// <summary>Architecture-sensitive reverse: slow consumer, early response, H2 duplex, WebSocket echo.</summary>
    CompareArch,
    /// <summary>
    /// Unary gRPC Echo over H2 TLS (TWP / YARP / nginx grpc_pass / HAProxy / Envoy) — RPC/s @ c=64.
    /// Includes H2 TLS→H2 TLS and H2 TLS→h2c comparison groups.
    /// </summary>
    CompareGrpc,
    /// <summary>WebSocket echo over H1 TLS→H1 TLS (dual-TLS / proxy_ssl style).</summary>
    CompareWsH1Tls,
    /// <summary>WebSocket echo over H2 TLS RFC 8441 extended CONNECT → H1 plain origin.</summary>
    CompareWsH2,
    /// <summary>
    /// Saturation control: origin-direct (+ optional bombardier) and H1 plain reverse peers in one session.
    /// </summary>
    CompareSaturation,
    /// <summary>
    /// Product editions: library H1 baselines + CLI daemon / CLI+Plus / CLI+Intercept arms.
    /// </summary>
    CompareEditions,
    /// <summary>Bulk transfer: 4 MiB download and 4 MiB upload across the four headline wires.</summary>
    CompareBulk,
    /// <summary>Server-sent events: small flushed events on H1 TLS, H2 TLS, and H3.</summary>
    CompareSse,
    /// <summary>Realistic 4-8 KiB request and response header blocks on the four headline wires.</summary>
    CompareHeaders,
    /// <summary>Opaque tunnels: HTTP/1.1 CONNECT, SOCKS5, and MASQUE CONNECT-UDP, library and CLI.</summary>
    CompareTunnels,
    /// <summary>Nightly scale and chaos: held-open connection mass, abort storms, Expect: 100-continue.</summary>
    CompareScale,
    /// <summary>
    /// Managed-versus-platform proxy stack no-regression gate: the three headline reverse wires
    /// (H1 TLS, H2 TLS, H3) run twice, once on the shipping managed stack and once with
    /// <c>--platform-stack</c>, and <c>validate-managed-vs-platform.ps1</c> scores the pair.
    /// </summary>
    CompareManagedVsPlatform,
    /// <summary>
    /// Shipped-CLI versus library parity: each of the four standalone reverse wires runs the library
    /// arm beside its <c>titanium run</c> twin in one comparison group, so a wiki row can hold the
    /// library, the shipped binary, and any native peer measured in the same job.
    /// </summary>
    CompareCli,
    /// <summary>Shipped CLI daemon: H1 plain forwardHost (product defaults).</summary>
    TwpCliReverseHttp1,
    /// <summary>Shipped CLI daemon: H1 TLS terminate → cleartext origin.</summary>
    TwpCliReverseHttp1Tls,
    /// <summary>Shipped CLI daemon: single route table ≡ ForwardHost.</summary>
    TwpCliReverseHttp1Route,
    /// <summary>CLI + Plus enabled (no options) — control-plane only.</summary>
    TwpCliPlusBaseHttp1,
    /// <summary>CLI + Plus + cache.enable.</summary>
    TwpCliPlusCacheHttp1,
    /// <summary>CLI + route RequestHeaderSet transform (forces session / intercept path).</summary>
    TwpCliInterceptHttp1,
    /// <summary>CLI + Plus WAF deny-list only (<c>waf.mode=off</c>) with denyPaths that do not match probe traffic.</summary>
    TwpCliPlusWafHttp1,
    /// <summary>CLI + Plus WAF screening (<c>waf.mode=detect</c>, no denyPaths) on the session path.</summary>
    TwpCliPlusWafScreenHttp1,
    /// <summary>CLI + Plus CIDR allow 127.0.0.0/8.</summary>
    TwpCliPlusCidrHttp1,
    /// <summary>CLI + Plus JWT (RS256 JWKS) with Authorization Bearer on every request.</summary>
    TwpCliPlusJwtHttp1,
    /// <summary>CLI + Plus in-memory rate limit with a very high ceiling.</summary>
    TwpCliPlusRateLimitHttp1,
    /// <summary>CLI + fleet rateLimit (scope:fleet, local fail-mode, no Redis) with a very high ceiling.</summary>
    TwpCliPlusFleetRateLimitHttp1,
    /// <summary>CLI + Plus advisory manager agent against an unreachable manager (loop cost only).</summary>
    TwpCliPlusManagerAgentHttp1,
    /// <summary>CLI + Plus active health against ForwardHost+cluster destinations.</summary>
    TwpCliPlusResilienceHttp1,
    /// <summary>CLI + Plus file discovery with mid-ramp rewrite.</summary>
    TwpCliPlusDiscoveryFileHttp1,
    /// <summary>CLI + Plus-base with background control-plane /metrics + /v1/snapshot scrape.</summary>
    TwpCliPlusMetricsScrapeHttp1,
    /// <summary>CLI + Plus cache.enable with Cache-Control origin; warm then measure.</summary>
    TwpCliPlusCacheHitHttp1,
    /// <summary>CLI + Plus CORS response headers on terminate-lite.</summary>
    TwpCliPlusCorsHttp1,
    /// <summary>CLI + Plus circuit breaker (session path; expects intercept-like cost).</summary>
    TwpCliPlusCircuitHttp1,
    /// <summary>CLI + Plus idempotent retry (session path; expects intercept-like cost).</summary>
    TwpCliPlusRetryHttp1,
    /// <summary>CLI staticFiles.root tiny file.</summary>
    TwpCliStaticHttp1,
    /// <summary>CLI logging.enabled + Info file sink.</summary>
    TwpCliLoggingHttp1,
    /// <summary>CLI LeastTime LB across two healthy origins.</summary>
    TwpCliLbLeastTimeHttp1,
    /// <summary>CLI .twp site-file listen/forward dialect.</summary>
    TwpCliDialectTwpHttp1,
    /// <summary>Load generator → origin child only (no proxy); calibration ceiling for reverse peers.</summary>
    OriginDirect,
    /// <summary>No-proxy H1 TLS client-handler arm: load generator → HTTPS HTTP/1 origin child.</summary>
    OriginDirectH1Tls,
    /// <summary>No-proxy H2 TLS client-handler arm: load generator → HTTPS HTTP/2 origin child.</summary>
    OriginDirectH2Tls,
    /// <summary>No-proxy H3 client-handler arm: load generator → managed QUIC HTTP/3 origin child.</summary>
    OriginDirectH3,
    /// <summary>
    /// Direct client-handler pair: H1 TLS, H2 TLS, and H3 origin-direct arms, run with
    /// <c>--client-tls managed</c> and <c>--client-tls dotnet</c> to compare
    /// <c>TitaniumHttpHandler</c> with <c>SocketsHttpHandler</c>.
    /// </summary>
    CompareHandler,
    /// <summary>Managed reverse peer H2 TLS → HTTPS HTTP/2 origin.</summary>
    YarpReverseHttp2ToHttps,
    ExplicitPoolSweep,
    /// <summary>CLI route policy with a ceiling high enough that probe traffic is allowed.</summary>
    TwpCliPoliciesHttp1,
    /// <summary>CLI mirror of each request onto the same origin.</summary>
    TwpCliMirrorHttp1,
    /// <summary>CLI cluster client cap and connect timeout, so the pool key is not the process default.</summary>
    TwpCliClusterClientHttp1,
    /// <summary>CLI session-path status retry configured, origin always 200.</summary>
    TwpCliRetryHttp1,
    /// <summary>CLI concurrent upstream connection cap (budget allocated, high enough not to 503).</summary>
    TwpCliConnCapHttp1,
    /// <summary>CLI extAuth policy whose service allows every request, so each request pays one subrequest.</summary>
    TwpCliExtAuthHttp1,
    /// <summary>CLI route middleware: Lua plugin whose request-headers phase does nothing.</summary>
    TwpCliScriptLuaNoopHttp1,
    /// <summary>CLI route middleware: Lua plugin that sets one request header.</summary>
    TwpCliScriptLuaHeaderHttp1,
    /// <summary>CLI route middleware: proxy-wasm module that continues every request.</summary>
    TwpCliScriptWasmNoopHttp1,
    /// <summary>CLI route to a 20 ms origin, no script (baseline for the slow-upstream script arm).</summary>
    TwpCliSlowUpstreamHttp1,
    /// <summary>CLI no-op Lua plugin in front of the 20 ms origin (latency must stay flat).</summary>
    TwpCliScriptLuaSlowUpstreamHttp1,
    /// <summary>CLI with a Lua plugin on one of fifty routes while the load hits a plugin-free route.</summary>
    TwpCliScript1In50Http1,
    /// <summary>CLI route middleware: .NET PassthroughPlugin that only calls next.</summary>
    TwpCliPluginDotNetNoopHttp1,
    /// <summary>Leftover placeholder (F01): geo policy arm; same config as reverse-http1-route until P3.</summary>
    TwpCliGeoHttp1,
    /// <summary>Leftover placeholder (F01): H2-to-H2 compression; same as reverse-http1-route until P4.</summary>
    TwpCliCompressH2H2,
    /// <summary>Leftover placeholder (F01): H3 compression; same as reverse-http1-route until P4.</summary>
    TwpCliCompressH3,
    /// <summary>Leftover placeholder (F01): gRPC health probe; same as reverse-http1-route until P5a.</summary>
    TwpCliHealthGrpcHttp1,
    /// <summary>Leftover placeholder (F01): zone-aware LB; same as reverse-http1-route until P7.</summary>
    TwpCliZoneAwareHttp1,
    /// <summary>Leftover placeholder (F01): TCP TLS terminate; same as reverse-http1-route until P6.</summary>
    TwpCliTcpTlsTerm,
    /// <summary>Leftover placeholder (F01): WebSocket over HTTP/3; same as reverse-http1-route until P1.</summary>
    TwpWsH3,
    /// <summary>Leftover placeholder (F01): zstd compression; same as reverse-http1-route until P4.5.</summary>
    TwpCliCompressZstdHttp1,
    /// <summary>Leftover placeholder (F01): overload protection; same as reverse-http1-route until P12.</summary>
    TwpCliOverloadHttp1,
    /// <summary>Leftover placeholder (F01): hot restart; same as reverse-http1-route until P11.</summary>
    TwpCliHotRestartHttp1,

    /// <summary>Shipped CLI daemon: H2 TLS terminate → cleartext HTTP/1 origin (<c>enableHttp2</c>).</summary>
    TwpCliReverseHttp2,

    /// <summary>Shipped CLI daemon: dual-listen H3 terminate → cleartext HTTP/1 origin (<c>enableHttp3</c>).</summary>
    TwpCliReverseHttp3Cleartext,

    /// <summary>Shipped CLI daemon: mTLS listener (client certificate required) → cleartext HTTP/1 origin.</summary>
    TwpCliMutualTlsHttp1,

    /// <summary>Shipped CLI daemon: Plus JWT authentication plus an in-memory rate limit on one route.</summary>
    TwpCliPlusJwtRateLimitHttp1,

    /// <summary>Shipped CLI daemon: JSON access log line on every request → cleartext HTTP/1 origin.</summary>
    TwpCliAccessLogJson,

    /// <summary>Opaque HTTP/1.1 <c>CONNECT</c> tunnel through the library explicit listener.</summary>
    ConnectTunnel,

    /// <summary>SOCKS5 <c>CONNECT</c> tunnel through the library SOCKS listener.</summary>
    Socks5Tunnel,

    /// <summary>MASQUE <c>CONNECT-UDP</c> tunnel through the library MASQUE listener.</summary>
    MasqueConnectUdp,

    /// <summary>Shipped CLI daemon: opaque HTTP/1.1 <c>CONNECT</c> tunnel listener.</summary>
    TwpCliConnectTunnel,

    /// <summary>Shipped CLI daemon: SOCKS5 tunnel listener.</summary>
    TwpCliSocks5Tunnel,

    /// <summary>Shipped CLI daemon: MASQUE <c>CONNECT-UDP</c> listener.</summary>
    TwpCliMasqueConnectUdp,

    /// <summary>SOCKS4 <c>CONNECT</c> tunnel through the library SOCKS listener.</summary>
    Socks4Tunnel,

    /// <summary>Shipped CLI daemon: SOCKS4 tunnel on the SOCKS listener.</summary>
    TwpCliSocks4Tunnel,

    /// <summary>Explicit HTTP forward proxy to a cleartext origin.</summary>
    ForwardHttp1,

    /// <summary>Explicit HTTP forward proxy, then TLS to an HTTPS origin.</summary>
    ForwardHttps,

    /// <summary>Shipped CLI explicit forward proxy to a cleartext origin.</summary>
    TwpCliForwardHttp1,

    /// <summary>Shipped CLI explicit forward proxy, then TLS to an HTTPS origin.</summary>
    TwpCliForwardHttps,

    /// <summary>Library reverse proxy that reaches the origin through a loopback HTTP hop.</summary>
    UpstreamChainHttp1,

    /// <summary>Shipped CLI reverse proxy that reaches the origin through a loopback HTTP hop.</summary>
    TwpCliUpstreamChainHttp1
}

internal sealed class RampOptions
{
    public required ProbeMode Mode { get; init; }
    public string? NginxPath { get; init; }
    public string? HaproxyPath { get; init; }
    public string? EnvoyPath { get; init; }
    public string ResultsDir { get; init; } = Path.Combine("results");
    public int[] ConcurrencySteps { get; init; } = [8, 16, 24, 32, 48, 64, 128, 256, 512];
    public TimeSpan Warmup { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan StepDuration { get; init; } = TimeSpan.FromSeconds(20);
    public double MaxErrorRatePercent { get; init; } = 0.1;
    public double Http1P99MsSlo { get; init; } = 50;
    public double HttpsMitmP99MsSlo { get; init; } = 100;
    public double Http2P99MsSlo { get; init; } = 100;
    public double Http3P99MsSlo { get; init; } = 150;
    public int? MaxCachedConnections { get; init; }
    /// <summary>How many full arm sequences to run; peaks are median-aggregated (L1 runner noise).</summary>
    public int Repeats { get; init; } = 1;
    /// <summary>
    /// After the first SLO fail on an arm that previously passed, run one more concurrency step
    /// (peak confirmation) then stop the arm. Default on — matches industry load-tool behavior.
    /// </summary>
    public bool StopOnSloFail { get; init; } = true;
    /// <summary>
    /// Wall-clock cap per arm. Null = derive from concurrency steps × (warmup+measure) + overhead.
    /// Prevents a single stuck measure (MsQuic/bombardier/child READY) from burning the 345m GHA step.
    /// </summary>
    public TimeSpan? ArmTimeout { get; init; }
    /// <summary>
    /// Exclusive comparison-group partition for GHA (1-based <c>i/n</c>). Null or <c>all</c> = no
    /// split. Shards wiki rows (Client×Origin + workload), not individual arms, so TWP÷YARP and
    /// Lite÷Reverse stay same-job. Applied after capability / QuicListener filtering.
    /// </summary>
    public (int Index, int Count)? ArmShard { get; init; }
    /// <summary>
    /// Run exactly one comparison group (wiki row), e.g. <c>h1c-h1c</c> or <c>h3-h3-body64k</c>.
    /// Used by the row-level GHA suite; list keys with <c>--print-groups</c>. Applied after the
    /// capability / QuicListener filters, like <see cref="ArmShard"/>.
    /// </summary>
    public string? ArmGroupKey { get; init; }
    /// <summary>
    /// When set, keep only arms whose name contains this substring (case-insensitive).
    /// Surgical re-runs (e.g. <c>nc-tiny</c> after a Mac TLS handshake fix).
    /// </summary>
    public string? ArmNameContains { get; init; }
    /// <summary>
    /// When set, drop arms whose name matches this filter (<see cref="ArmNameMatches"/>).
    /// Windows and macOS product jobs pass <c>twp-mitm-</c> so MITM stays Linux-only.
    /// </summary>
    public string? ArmNameExcludes { get; init; }
    /// <summary>Default workload when an arm does not override (preserves tiny-GET matrix).</summary>
    public WorkloadOptions Workload { get; init; } = WorkloadOptions.TinyGet;

    /// <summary>
    /// Ramp the proxy on the managed TLS and QUIC stacks. Managed TLS 1.3 does not use
    /// <c>Network.framework</c>, so the macOS platform TCP TLS 1.3 skip does not apply.
    /// </summary>
    public bool UseManagedStack { get; init; }

    /// <summary>
    /// Comparison-group tier: <c>core</c> (headline wiki rows), <c>exotic</c> (the exact
    /// complement), or <c>all</c> (default). Applied in <c>ListArms</c> before the shard /
    /// group-key selection and in <c>ListArmGroups</c>, so <c>i/n</c> batching and
    /// <c>--print-groups</c> always describe the same rows.
    /// </summary>
    public string Tier { get; init; } = ComparisonGroup.TierAll;

    /// <summary>
    /// Target OS for a cross-OS matrix build: <c>windows</c>, <c>macos</c>, or null for the
    /// local host. For <c>compare-editions</c> it restricts the emitted rows to
    /// <see cref="ComparisonGroup.CrossOsEditionKeys"/> so the Windows and macOS legs run the
    /// shipped CLI rows they can actually start.
    /// </summary>
    public string? ForOs { get; init; }
}

internal static class RampOrchestrator
{
    /// <summary>
    /// Resolve runnable arm names for <paramref name="options"/> (capability filter + optional shard).
    /// Used by <c>--print-arms</c> for local shard atomicity checks.
    /// </summary>
    public static IReadOnlyList<string> ListArmNames(RampOptions options) =>
        ListArms(options, applySelection: true).Select(a => a.Name).ToList();

    /// <summary>
    /// Every comparison group (wiki row) for the mode, ignoring shard / group / name selection and the
    /// host's QUIC support. The group list must be host-independent: the suite's prep job runs before
    /// libmsquic is installed, and dropping HTTP/3 groups there silently skips those wiki rows on every
    /// OS. The legs apply the real capability filters when they run.
    /// With <paramref name="excludeMacOsTcpTls"/>, rows that need TCP TLS 1.3
    /// (<see cref="ComparisonGroup.KeyUsesTcpTls"/>) are omitted so the suite can compute the macOS
    /// matrix from this single source of truth instead of duplicating wire regexes in PowerShell.
    /// </summary>
    public static IReadOnlyList<(string Key, int ArmCount)> ListArmGroups(RampOptions options,
        bool excludeMacOsTcpTls = false)
    {
        var tier = ComparisonGroup.NormalizeTier(options.Tier);
        var forOs = NormalizeForOs(options.ForOs);

        if (options.Mode == ProbeMode.CompareEditions)
        {
            return ComparisonGroup.ListEditionGroups()
                .Where(g => CrossOsEditionFilter(g.Key, forOs))
                .Where(g => ComparisonGroup.MatchesTier("compare-editions", g.Key, tier))
                .Where(g => !excludeMacOsTcpTls || !ComparisonGroup.KeyUsesTcpTls(g.Key))
                .ToList();
        }

        var arms = ListArms(options, applySelection: false, filterQuic: false);
        if (excludeMacOsTcpTls)
            arms = arms.Where(a => !ComparisonGroup.ArmUsesTcpTls(a.Mode, a.Name)).ToList();

        return ComparisonGroup.ListGroups(arms, a => ComparisonGroup.Key(a.Mode, a.Name));
    }

    /// <summary>
    /// Apply the <c>--tier</c> and <c>--for-os</c> selections to an arm list. Both are properties
    /// of the requested matrix, not of the host, so this must run before any <c>i/n</c> shard:
    /// otherwise a shard would batch a different arm set than <c>--print-groups</c> reports.
    /// <c>--print-arms</c> passes <paramref name="log"/> false because its stdout is the arm list.
    /// </summary>
    private static List<ArmSpec> ApplyTierAndForOs(List<ArmSpec> arms, RampOptions options, bool log)
    {
        var tier = ComparisonGroup.NormalizeTier(options.Tier);
        if (!ComparisonGroup.IsAllTier(tier))
        {
            var modeName = ServeProxyHost.ModeName(options.Mode);
            var beforeTier = arms.Count;
            arms = arms.Where(a => ComparisonGroup.ArmMatchesTier(a.Mode, modeName, a.Name, tier)).ToList();
            if (log)
                ProbeLog.Info($"tier {tier}: {arms.Count}/{beforeTier} arms.");
        }

        var forOs = NormalizeForOs(options.ForOs);
        if (forOs != null && options.Mode == ProbeMode.CompareEditions)
        {
            var beforeOs = arms.Count;
            arms = arms.Where(a => EditionArmRunsOn(a.Name, forOs)).ToList();
            if (log)
                ProbeLog.Info($"for-os {forOs}: {arms.Count}/{beforeOs} edition arms.");
        }

        return arms;
    }

    /// <summary>
    /// Keep only arms that belong to the cross-OS CLI edition rows. Windows and macOS run three
    /// shipped-CLI rows (<c>edition-cli-h1</c>, <c>edition-cli-tls</c>, <c>edition-route</c>); every
    /// other edition row needs a Linux-only native or a Plus/Intercept feature arm.
    /// </summary>
    private static bool EditionArmRunsOn(string armName, string forOs)
    {
        if (forOs is not ("windows" or "macos"))
            return true;
        foreach (var key in ComparisonGroup.CrossOsEditionKeys)
        {
            if (ComparisonGroup.EditionGroupContainsArm(key, armName))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Restrict a cross-OS editions build to the rows Windows and macOS can actually start.
    /// Linux (<c>forOs</c> null) keeps every edition row.
    /// </summary>
    private static bool CrossOsEditionFilter(string groupKey, string? forOs) =>
        forOs == null || ComparisonGroup.CrossOsEditionKeys.Contains(groupKey);

    /// <summary>Accept <c>windows</c>, <c>macos</c> (alias <c>mac</c>), and <c>linux</c>; anything else is local host.</summary>
    private static string? NormalizeForOs(string? forOs)
    {
        if (string.IsNullOrWhiteSpace(forOs))
            return null;
        var value = forOs.Trim();
        if (value.Equals("windows", StringComparison.OrdinalIgnoreCase)
            || value.Equals("win", StringComparison.OrdinalIgnoreCase))
            return "windows";
        if (value.Equals("macos", StringComparison.OrdinalIgnoreCase)
            || value.Equals("mac", StringComparison.OrdinalIgnoreCase))
            return "macos";
        return null;
    }

    /// <summary>
    /// macOS .NET 11 TCP TLS 1.3 runs on <c>Network.framework</c> (<c>UseNetworkFramework</c>), which
    /// cannot sustain concurrent handshakes (about one or two per process) and can crash the origin in
    /// <c>SafeDeleteNwContext</c> on a TCP RST. Both are upstream: dotnet/runtime#138774. Setting
    /// <c>TWP_RPS_ALLOW_MACOS_TLS13=1</c> re-enables those arms to re-test a fixed .NET preview.
    /// Cleartext TCP and cleartext HTTP/3 (<c>h3-h1c</c>, <c>h3-h2c</c>, <c>h3-h3</c>) arms keep running.
    /// HTTP/3 with a TCP-TLS origin (<c>h3-h1tls</c>, <c>h3-h2tls</c>) is still skipped.
    /// Managed stacks do not use that backend: <see cref="RampOptions.UseManagedStack"/> covers the
    /// proxy, and <c>--client-tls managed</c> covers the load generator, so either one keeps the
    /// TCP TLS 1.3 arms. The same predicate gates <c>--print-groups --for-os macos</c> in
    /// <c>Cli.cs</c>, so the listed rows and the ramp always agree.
    /// </summary>
    /// <summary>
    ///     Peer comparison modes whose load generator runs against a non-Titanium TLS peer and therefore
    ///     forces the managed client on Windows. <c>CompareHandler</c> is excluded: it selects the client
    ///     stack with <c>--client-tls managed|dotnet</c>, so forcing managed would make the two values
    ///     measure the same generator.
    /// </summary>
    internal static bool IsPeerComparisonMode(ProbeMode mode)
    {
        if (mode == ProbeMode.CompareHandler)
            return false;
        var name = mode.ToString();
        return name.StartsWith("Compare", StringComparison.Ordinal)
            || name.StartsWith("NginxReverse", StringComparison.Ordinal)
            || name.StartsWith("HaproxyReverse", StringComparison.Ordinal)
            || name.StartsWith("EnvoyReverse", StringComparison.Ordinal)
            || name.StartsWith("YarpReverse", StringComparison.Ordinal)
            || PeerWire.TryGet(mode, out _);
    }

    internal static bool ForcesManagedClientTls(bool isWindows, ProbeMode mode) =>
        isWindows && IsPeerComparisonMode(mode);

    /// <summary>
    ///     Returns an error when a row reports an HttpClient generator that does not match the requested
    ///     <c>--client-tls</c> value. Non-HttpClient generators (QUIC, raw, tunnel, bombardier) do not use
    ///     the client TLS setting and are left alone.
    /// </summary>
    internal static string? ClientGeneratorMismatch(bool expectedManaged, string generatorLabel,
        string reportedGenerator)
    {
        var expected = EmbeddedLoadGenerator.ClientGeneratorName(expectedManaged);
        var reportedIsHttpClient =
            string.Equals(reportedGenerator, EmbeddedLoadGenerator.ManagedGeneratorName, StringComparison.Ordinal)
            || string.Equals(reportedGenerator, EmbeddedLoadGenerator.DotNetGeneratorName, StringComparison.Ordinal);
        if (!reportedIsHttpClient)
            return null;
        if (string.Equals(reportedGenerator, expected, StringComparison.Ordinal)
            && string.Equals(generatorLabel, expected, StringComparison.Ordinal))
            return null;
        return $"Requested --client-tls {(expectedManaged ? "managed" : "dotnet")} requires CSV generator " +
               $"'{expected}', but the row reported '{reportedGenerator}' (label '{generatorLabel}').";
    }

    internal sealed class GeneratorMismatchException(string message) : Exception(message);

    internal static bool IsMacOsTcpTlsBlocked(RampOptions options) =>
        !options.UseManagedStack
        && !EmbeddedLoadGenerator.UseManagedClientTls
        && OperatingSystem.IsMacOS()
        && !IsEnvTrue("TWP_RPS_ALLOW_MACOS_TLS13");

    private static bool IsEnvTrue(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(value)
            && value.Trim() is "1" or "true" or "True";
    }

    /// <summary>Drop the arms whose rows need macOS TCP TLS 1.3. Returns how many were removed.</summary>
    private static int RemoveMacOsTcpTlsArms(List<ArmSpec> arms) =>
        arms.RemoveAll(a => ComparisonGroup.ArmUsesTcpTls(a.Mode, a.Name));

    private static void LogMacOsTcpTlsSkip(int removed)
    {
        // Synchronous: --print-arms exits immediately, and the async ProbeLog channel can drop the
        // line. assert-ramp-complete treats a zero-arm macOS shard as the TLS skip only when this
        // dotnet/runtime#138774 line is actually on stdout.
        Console.Out.WriteLine(
            "macOS .NET 11 TCP TLS 1.3 is blocked upstream by dotnet/runtime#138774 " +
            "(https://github.com/dotnet/runtime/issues/138774) — skipping " +
            removed.ToString(CultureInfo.InvariantCulture) +
            " arm(s) that use SslStream TLS; set TWP_RPS_ALLOW_MACOS_TLS13=1 to re-test. " +
            "Cleartext TCP and cleartext HTTP/3 (h3-h1c, h3-h2c, h3-h3) arms keep running; " +
            "HTTP/3 with TCP-TLS origins (h3-h1tls, h3-h2tls) stay skipped.");
        Console.Out.Flush();
    }

    private static List<ArmSpec> ListArms(RampOptions options, bool applySelection, bool filterQuic = true)
    {
        var nginxExe = NginxHost.ResolveNginxExecutable(options.NginxPath);
        var haproxyExe = HaproxyHost.ResolveHaproxyExecutable(options.HaproxyPath);
        var envoyExe = EnvoyHost.ResolveEnvoyExecutable(options.EnvoyPath);
        var nginxHttp3 = nginxExe != null && NginxHost.SupportsHttp3Module(NginxHost.ReadConfigureArguments(nginxExe));
        var nginxH2c = NginxHost.SupportsPriorKnowledgeH2c(nginxExe);
        var haproxyQuic = haproxyExe != null && HaproxyHost.SupportsQuic(haproxyExe);
        var envoyHttp3 = envoyExe != null && EnvoyHost.SupportsHttp3(envoyExe);
        var bombardierAvailable = BombardierLoadGenerator.IsAvailable();
        var arms = ResolveArms(options.Mode, nginxExe != null, nginxHttp3, bombardierAvailable,
            haproxyExe != null, haproxyQuic, envoyExe != null, envoyHttp3, nginxH2c,
            PingoraHost.ResolvePingoraExecutable() != null).ToList();
        if (filterQuic && !System.Net.Quic.QuicListener.IsSupported)
        {
            arms = arms.Where(a =>
                a.Mode is not (ProbeMode.ReverseHttp3 or ProbeMode.ReverseHttp3Cleartext
                    or ProbeMode.YarpReverseHttp3Cleartext or ProbeMode.NginxReverseHttp3Cleartext
                    or ProbeMode.NginxReverseHttp3ToHttpsHttp1
                    or ProbeMode.HaproxyReverseHttp3Cleartext or ProbeMode.HaproxyReverseHttp3ToHttpsHttp1
                    or ProbeMode.EnvoyReverseHttp3Cleartext or ProbeMode.EnvoyReverseHttp3ToHttpsHttp1
                    or ProbeMode.ReverseHttp1ToHttp3 or ProbeMode.YarpReverseHttp1ToHttp3
                    or ProbeMode.ReverseHttp1PlainToHttp3 or ProbeMode.YarpReverseHttp1PlainToHttp3
                    or ProbeMode.ReverseHttp2ToHttp3 or ProbeMode.YarpReverseHttp2ToHttp3
                    or ProbeMode.ReverseHttp3ToHttp2 or ProbeMode.YarpReverseHttp3ToHttp2
                    or ProbeMode.ReverseHttp3ToH2c or ProbeMode.YarpReverseHttp3ToH2c
                    or ProbeMode.YarpReverseHttp3ToHttp3
                    or ProbeMode.YarpReverseHttp3ToHttpsHttp1
                    or ProbeMode.ReverseH2cToH3 or ProbeMode.YarpReverseH2cToH3
                    or ProbeMode.MitmHttp3ToHttp1)
                && !PeerWire.IsHttp3ClientOrOrigin(a.Mode)).ToList();
        }

        arms = MoveNginxArmsLastWithinGroups(arms);

        // Tier and cross-OS selection are properties of the arm set, not of the host, so they run
        // before the shard partition: `i/n` then batches the same rows that `--print-groups`
        // lists for the same tier, and an exotic shard never depends on a core arm's position.
        arms = ApplyTierAndForOs(arms, options, log: false);

        if (applySelection)
        {
            if (options.ArmShard is { } shard)
                arms = ApplyArmShard(arms, options.Mode, shard.Index, shard.Count);
            if (!string.IsNullOrWhiteSpace(options.ArmGroupKey))
                arms = ApplyArmGroup(arms, options.ArmGroupKey);
        }

        // TLS exclusion after --arm-shard / group key. Filtering first reindexes numeric shards and
        // makes an empty HTTP/3 shard (QUIC unavailable) look like the dotnet/runtime#138774 skip.
        // Log only when this selection had arms and the TLS filter removed some of them.
        // A managed-stack run does not use the platform TLS backend, so those arms stay.
        if (filterQuic && IsMacOsTcpTlsBlocked(options))
        {
            var beforeTls = arms.Count;
            var removed = RemoveMacOsTcpTlsArms(arms);
            if (beforeTls > 0 && removed > 0)
                LogMacOsTcpTlsSkip(removed);
        }

        if (!applySelection)
            return arms;

        // After sharding: run every nginx peer last in the job so a macOS nginx wedge
        // cannot take down non-nginx arms that already finished (CSV rows are flushed).
        arms = MoveNginxArmsToEnd(arms);

        if (!string.IsNullOrWhiteSpace(options.ArmNameContains))
        {
            var needle = options.ArmNameContains.Trim();
            arms = arms.Where(a => a.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (!string.IsNullOrWhiteSpace(options.ArmNameExcludes))
            arms = arms.Where(a => !ArmNameMatches(a.Name, options.ArmNameExcludes)).ToList();

        return arms;
    }

    public static async Task<int> RunAsync(RampOptions options, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(options.ResultsDir);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var csvPath = Path.Combine(options.ResultsDir, $"rps-ramp-{stamp}.csv");
        var tlsSidecarPath = Path.Combine(options.ResultsDir, $"rps-ramp-{stamp}.tls.tsv");
        TlsParityProbe.SetSidecarPath(tlsSidecarPath);

        string? nginxVersion = null;
        var nginxExe = NginxHost.ResolveNginxExecutable(options.NginxPath);
        if (nginxExe != null)
            nginxVersion = ProbeNginxVersion(nginxExe);

        string? haproxyVersion = null;
        var haproxyExe = HaproxyHost.ResolveHaproxyExecutable(options.HaproxyPath);
        if (haproxyExe != null)
            haproxyVersion = ProbeHaproxyVersion(haproxyExe);

        string? envoyVersion = null;
        var envoyExe = EnvoyHost.ResolveEnvoyExecutable(options.EnvoyPath);
        if (envoyExe != null)
            envoyVersion = ProbeEnvoyVersion(envoyExe);

        ProbeLog.Info(MachineInfo.FormatReport(nginxVersion, haproxyVersion, envoyVersion,
            PingoraHost.ResolvePingoraExecutable() is { } pingoraExe ? PingoraHost.ProbeVersion(pingoraExe) : null));
        MachineInfo.EnsureWikiHostFramework();
        ProbeLog.Info("Close browsers and other heavy apps before a publishable run.");
        if (options.Mode is ProbeMode.CompareSaturation or ProbeMode.OriginDirect
            or ProbeMode.OriginDirectH1Tls or ProbeMode.OriginDirectH2Tls or ProbeMode.OriginDirectH3
            or ProbeMode.CompareHandler)
        {
            ProbeLog.Info(
                "Process split: origin-direct arms are two OS processes (load generator + origin child); proxy arms remain three.");
        }
        else
        {
            ProbeLog.Info("Process split: every arm is three OS processes (load generator + origin child + proxy child).");
        }

        if (options.Repeats > 1)
            ProbeLog.Info($"Repeats={options.Repeats} (median peak RPS per arm — dampens GHA runner noise).");
        ProbeLog.Info(string.Empty);

        await using var csv = new StreamWriter(csvPath);
        await CsvWriter.WriteHeaderAsync(csv);

        var requestedManagedClientTls = EmbeddedLoadGenerator.UseManagedClientTls;
        var forcesManagedClientTls = ForcesManagedClientTls(OperatingSystem.IsWindows(), options.Mode);
        if (forcesManagedClientTls)
        {
            Environment.SetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable, "managed");
            ProbeLog.Info("Windows peer comparison: forcing --client-tls managed so the load generator adds ~0 lsass CPU.");
        }

        var expectedManagedClientTls = requestedManagedClientTls || forcesManagedClientTls;

        using var lsass = LsassCpuSampler.TryCreate();
        var lsassBaselineBusyCores = lsass?.MeasureIdleBaselineBusyCores(TimeSpan.FromSeconds(1)) ?? 0;
        if (lsass != null)
        {
            ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                $"lsass sampler: active (idle baseline={lsassBaselineBusyCores:F4} busy cores)"));
        }

        var nginxHttp3 = nginxExe != null && NginxHost.SupportsHttp3Module(NginxHost.ReadConfigureArguments(nginxExe));
        var nginxH2c = NginxHost.SupportsPriorKnowledgeH2c(nginxExe);
        if (nginxExe != null && !nginxHttp3)
            ProbeLog.Info("nginx has no http_v3_module — skipping HTTP/3 native reverse arms (install nginx.org mainline on Linux).");
        if (options.Mode == ProbeMode.CompareProductSmoke && nginxExe != null && !nginxH2c)
            ProbeLog.Info("nginx is older than 1.25.1 — skipping the prior-knowledge h2c canary (needs http2 on; Ubuntu 24.04 is 1.24).");

        var haproxyQuic = haproxyExe != null && HaproxyHost.SupportsQuic(haproxyExe);
        if (haproxyExe != null && !haproxyQuic)
            ProbeLog.Info("haproxy has no USE_QUIC — skipping HTTP/3 HAProxy reverse arms (GHA Linux/macOS require QUIC).");

        var envoyHttp3 = envoyExe != null && EnvoyHost.SupportsHttp3(envoyExe);
        if (envoyExe != null && !envoyHttp3)
            ProbeLog.Info("envoy has no HTTP/3 — skipping HTTP/3 Envoy reverse arms.");

        var bombardierAvailable = BombardierLoadGenerator.IsAvailable();
        var arms = ResolveArms(options.Mode, nginxExe != null, nginxHttp3, bombardierAvailable,
            haproxyExe != null, haproxyQuic, envoyExe != null, envoyHttp3, nginxH2c,
            PingoraHost.ResolvePingoraExecutable() != null).ToList();
        if (!System.Net.Quic.QuicListener.IsSupported)
        {
            var removed = arms.RemoveAll(a =>
                a.Mode is ProbeMode.ReverseHttp3 or ProbeMode.ReverseHttp3Cleartext
                    or ProbeMode.YarpReverseHttp3Cleartext or ProbeMode.NginxReverseHttp3Cleartext
                    or ProbeMode.NginxReverseHttp3ToHttpsHttp1
                    or ProbeMode.HaproxyReverseHttp3Cleartext or ProbeMode.HaproxyReverseHttp3ToHttpsHttp1
                    or ProbeMode.EnvoyReverseHttp3Cleartext or ProbeMode.EnvoyReverseHttp3ToHttpsHttp1
                    or ProbeMode.ReverseHttp1ToHttp3 or ProbeMode.YarpReverseHttp1ToHttp3
                    or ProbeMode.ReverseHttp1PlainToHttp3 or ProbeMode.YarpReverseHttp1PlainToHttp3
                    or ProbeMode.ReverseHttp2ToHttp3 or ProbeMode.YarpReverseHttp2ToHttp3
                    or ProbeMode.ReverseHttp3ToHttp2 or ProbeMode.YarpReverseHttp3ToHttp2
                    or ProbeMode.ReverseHttp3ToH2c or ProbeMode.YarpReverseHttp3ToH2c
                    or ProbeMode.YarpReverseHttp3ToHttp3
                    or ProbeMode.YarpReverseHttp3ToHttpsHttp1
                    or ProbeMode.ReverseH2cToH3 or ProbeMode.YarpReverseH2cToH3
                    or ProbeMode.MitmHttp3ToHttp1
                || PeerWire.IsHttp3ClientOrOrigin(a.Mode));
            if (removed > 0)
                ProbeLog.Info("QuicListener is not supported on this host — skipping HTTP/3 arms.");
        }

        arms = MoveNginxArmsLastWithinGroups(arms);

        // Tier / cross-OS selection before the shard, exactly as ListArms does for --print-arms,
        // so a `--tier exotic --arm-shard i/n` run covers the same rows --print-groups listed.
        arms = ApplyTierAndForOs(arms, options, log: true);

        if (options.ArmShard is { } shard)
        {
            var before = arms.Count;
            arms = ApplyArmShard(arms, options.Mode, shard.Index, shard.Count);
            ProbeLog.Info(
                $"arm-shard {shard.Index}/{shard.Count}: {arms.Count}/{before} arms after capability filter.");
        }

        if (!string.IsNullOrWhiteSpace(options.ArmGroupKey))
        {
            var before = arms.Count;
            arms = ApplyArmGroup(arms, options.ArmGroupKey);
            ProbeLog.Info(
                $"arm-group {options.ArmGroupKey}: {arms.Count}/{before} arms after capability filter.");
        }

        // Shard / group first, then the macOS TCP TLS 1.3 exclusion. Exit 0 for the
        // dotnet/runtime#138774 skip only when this selection had arms and the TLS filter is what
        // reduced it to zero. An empty HTTP/3 shard (QUIC unavailable) must fail non-zero.
        var armsBeforeMacTls = arms.Count;
        var macTcpTlsSkipped = 0;
        if (IsMacOsTcpTlsBlocked(options))
        {
            macTcpTlsSkipped = RemoveMacOsTcpTlsArms(arms);
            if (macTcpTlsSkipped > 0)
                LogMacOsTcpTlsSkip(macTcpTlsSkipped);
        }

        var macTlsEmptiedSelection = armsBeforeMacTls > 0 && arms.Count == 0;

        arms = MoveNginxArmsToEnd(arms);

        if (!string.IsNullOrWhiteSpace(options.ArmNameContains))
        {
            var needle = options.ArmNameContains.Trim();
            var before = arms.Count;
            arms = arms.Where(a => ArmNameMatches(a.Name, needle)).ToList();
            ProbeLog.Info($"arm-contains '{needle}': {arms.Count}/{before} arms.");
        }

        if (!string.IsNullOrWhiteSpace(options.ArmNameExcludes))
        {
            var needle = options.ArmNameExcludes.Trim();
            var before = arms.Count;
            arms = arms.Where(a => !ArmNameMatches(a.Name, needle)).ToList();
            ProbeLog.Info($"arm-excludes '{needle}': {arms.Count}/{before} arms.");
        }

        if (arms.Count == 0)
        {
            if (macTlsEmptiedSelection)
            {
                ProbeLog.Info(
                    "skip OK (blocked on macOS by upstream dotnet/runtime#138774): every arm for this mode/" +
                    "shard needs TCP TLS 1.3 on macOS .NET 11. Cleartext TCP and cleartext HTTP/3 " +
                    "(h3-h1c, h3-h2c, h3-h3) arms run on macOS; HTTP/3 with TCP-TLS origins " +
                    "(h3-h1tls, h3-h2tls) stay skipped.");
                // No CSV: the leg has nothing to measure, and the gate steps detect the empty run
                // from the missing file plus a successful ramp/completeness outcome. The writer is
                // still open here (await using), so dispose before deleting the empty header-only file.
                await csv.DisposeAsync().ConfigureAwait(false);
                if (File.Exists(csvPath))
                    File.Delete(csvPath);
                if (File.Exists(tlsSidecarPath))
                    File.Delete(tlsSidecarPath);
                return 0;
            }

            // CompareHaproxySmoke on Windows: HAProxy unavailable is the expected outcome (skip).
            if (options.Mode is ProbeMode.CompareHaproxySmoke && haproxyExe == null)
            {
                ProbeLog.Info("compare-haproxy-smoke: HAProxy not available on this OS (expected on Windows) — skip OK.");
                return 0;
            }

            if (options.Mode is ProbeMode.CompareEnvoySmoke && envoyExe == null)
            {
                ProbeLog.Info("compare-envoy-smoke: Envoy not available on this OS (expected on Windows) — skip OK.");
                return 0;
            }

            if (options.Mode is ProbeMode.ComparePingoraSmoke && PingoraHost.ResolvePingoraExecutable() == null)
            {
                return 0;
            }

            if (!string.IsNullOrWhiteSpace(options.ArmNameExcludes))
            {
                ProbeLog.Info($"arm-excludes '{options.ArmNameExcludes}' removed every arm — skip OK.");
                return 0;
            }

            ProbeLog.Error("No arms to run for this mode/host combination.");
            return 2;
        }

        if ((options.Mode is ProbeMode.NginxReverseHttp1 or ProbeMode.NginxReverseHttp1Tls
                or ProbeMode.NginxReverseHttp1ToHttps or ProbeMode.NginxReverseHttp1TlsToHttps
                or ProbeMode.NginxReverseHttp2 or ProbeMode.NginxReverseHttp2ToHttpsHttp1
                or ProbeMode.NginxReverseGrpc or ProbeMode.NginxReverseHttp3Cleartext
                or ProbeMode.NginxReverseHttp3ToHttpsHttp1
                or ProbeMode.Compare or ProbeMode.CompareHttp2
                or ProbeMode.CompareTls or ProbeMode.CompareTerminate or ProbeMode.CompareSame
                or ProbeMode.CompareBridges or ProbeMode.CompareHttp3Cleartext
                or ProbeMode.CompareBodies or ProbeMode.ComparePost or ProbeMode.CompareLossy
                or ProbeMode.CompareTlsCost or ProbeMode.CompareArch or ProbeMode.CompareSaturation
                or ProbeMode.CompareNginxHttps or ProbeMode.CompareGrpc
                or ProbeMode.CompareWsH1Tls or ProbeMode.CompareWsH2
            || PeerWire.IsProduct(options.Mode, PeerProduct.Nginx))
            && nginxExe == null)
        {
            ProbeLog.Info(NginxHost.NginxMissingMessage());
            ProbeLog.Info(string.Empty);
        }

        if ((options.Mode is ProbeMode.HaproxyReverseHttp1 or ProbeMode.HaproxyReverseHttp1Tls
                or ProbeMode.HaproxyReverseHttp1ToHttps or ProbeMode.HaproxyReverseHttp1TlsToHttps
                or ProbeMode.HaproxyReverseHttp2 or ProbeMode.HaproxyReverseHttp2ToHttpsHttp1
                or ProbeMode.HaproxyReverseHttp3Cleartext or ProbeMode.HaproxyReverseHttp3ToHttpsHttp1
                or ProbeMode.Compare or ProbeMode.CompareHttp2
                or ProbeMode.CompareTls or ProbeMode.CompareTerminate or ProbeMode.CompareSame
                or ProbeMode.CompareBridges or ProbeMode.CompareHttp3Cleartext
                or ProbeMode.CompareBodies or ProbeMode.ComparePost or ProbeMode.CompareLossy
                or ProbeMode.CompareTlsCost or ProbeMode.CompareArch or ProbeMode.CompareSaturation
                or ProbeMode.CompareCeiling or ProbeMode.CompareHaproxySmoke
                or ProbeMode.CompareGrpc or ProbeMode.CompareWsH1Tls or ProbeMode.CompareWsH2
            || PeerWire.IsProduct(options.Mode, PeerProduct.Haproxy))
            && haproxyExe == null)
        {
            ProbeLog.Info(HaproxyHost.HaproxyMissingMessage());
            ProbeLog.Info(string.Empty);
        }

        if ((options.Mode is ProbeMode.EnvoyReverseHttp1 or ProbeMode.EnvoyReverseHttp1Tls
                or ProbeMode.EnvoyReverseHttp1ToHttps or ProbeMode.EnvoyReverseHttp1TlsToHttps
                or ProbeMode.EnvoyReverseHttp2 or ProbeMode.EnvoyReverseHttp2ToHttpsHttp1
                or ProbeMode.EnvoyReverseHttp3Cleartext or ProbeMode.EnvoyReverseHttp3ToHttpsHttp1
                or ProbeMode.Compare or ProbeMode.CompareHttp2
                or ProbeMode.CompareTls or ProbeMode.CompareTerminate or ProbeMode.CompareSame
                or ProbeMode.CompareBridges or ProbeMode.CompareHttp3Cleartext
                or ProbeMode.CompareBodies or ProbeMode.ComparePost or ProbeMode.CompareLossy
                or ProbeMode.CompareTlsCost or ProbeMode.CompareArch or ProbeMode.CompareSaturation
                or ProbeMode.CompareCeiling or ProbeMode.CompareEnvoySmoke or ProbeMode.ComparePingoraSmoke
                or ProbeMode.CompareGrpc or ProbeMode.CompareWsH1Tls or ProbeMode.CompareWsH2
            || PeerWire.IsProduct(options.Mode, PeerProduct.Envoy))
            && envoyExe == null)
        {
            ProbeLog.Info(EnvoyHost.EnvoyMissingMessage());
            ProbeLog.Info(string.Empty);
        }

        var peakByArm = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        var rssByArm = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        var cpuByArm = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        var repeats = Math.Max(1, options.Repeats);
        var rampClock = Stopwatch.StartNew();
        for (var rep = 1; rep <= repeats; rep++)
        {
            if (repeats > 1)
                ProbeLog.Info($"=== repeat {rep}/{repeats} ===");

            var armTimeout = options.ArmTimeout ?? ComputeDefaultArmTimeout(options);
            if (rep == 1)
            {
                ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                    $"ArmTimeout={armTimeout.TotalMinutes:F1}m (stuck measure/READY/MsQuic cannot burn the full job)."));
            }

            foreach (var arm in arms)
            {
                var elapsed = rampClock.Elapsed;
                ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                    $"--- arm {arm.Name} starting --- elapsed={elapsed.TotalMinutes:F1}m"));
                ArmPeakResult peak;
                using (var armCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    armCts.CancelAfter(armTimeout);
                    using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(armCts.Token);
                    var heartbeat = StartArmHeartbeat(arm.Name, rampClock, heartbeatCts.Token);
                    try
                    {
                        peak = await RunArmAsync(arm, options, csv, nginxVersion, haproxyVersion, envoyVersion,
                            lsass, lsassBaselineBusyCores, expectedManagedClientTls, armCts.Token)
                            .WaitAsync(armTimeout + TimeSpan.FromSeconds(30), cancellationToken);
                    }
                    catch (Exception ex) when (ex is TimeoutException
                                              || (ex is OperationCanceledException
                                                  && !cancellationToken.IsCancellationRequested))
                    {
                        // Not a cert/OS prompt — usually MsQuic/bombardier/child stdout stall.
                        ProbeLog.Error(
                            $"Arm {arm.Name} timed out after {armTimeout.TotalMinutes:F1}m — skipping remaining steps for this arm.");
                        peak = new ArmPeakResult(0, null, null);
                    }
                    catch (GeneratorMismatchException ex)
                    {
                        ProbeLog.Error($"Arm {arm.Name} failed: {ex.Message}");
                        ProbeLog.Error("Run failed: CSV generator does not match the requested --client-tls value.");
                        return 1;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException
                                              || !cancellationToken.IsCancellationRequested)
                    {
                        ProbeLog.Error($"Arm {arm.Name} failed: {ex.GetType().Name}: {ex.Message}");
                        peak = new ArmPeakResult(0, null, null);
                    }
                    finally
                    {
                        heartbeatCts.Cancel();
                        try { await heartbeat.ConfigureAwait(false); }
                        catch (OperationCanceledException) { /* expected */ }
                    }
                }

                ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                    $"--- arm {arm.Name} done --- elapsed={rampClock.Elapsed.TotalMinutes:F1}m peak_rps={peak.PeakRps:F0}"));
                SweepMacStrayPeers();

                if (!peakByArm.TryGetValue(arm.Name, out var list))
                {
                    list = [];
                    peakByArm[arm.Name] = list;
                }

                list.Add(peak.PeakRps);
                if (peak.RssPeakBytes is { } rss)
                {
                    if (!rssByArm.TryGetValue(arm.Name, out var rssList))
                    {
                        rssList = [];
                        rssByArm[arm.Name] = rssList;
                    }

                    rssList.Add(rss);
                }

                if (peak.CpuAvgPct is { } cpu)
                {
                    if (!cpuByArm.TryGetValue(arm.Name, out var cpuList))
                    {
                        cpuList = [];
                        cpuByArm[arm.Name] = cpuList;
                    }

                    cpuList.Add(cpu);
                }

                ProbeLog.Info(string.Empty);
            }
        }

        if (options.Mode is ProbeMode.CompareSaturation)
            WriteSaturationSummary(peakByArm, rssByArm, cpuByArm);
        else
            WriteMedianSummary(peakByArm, rssByArm, cpuByArm);

        await csv.FlushAsync(cancellationToken);
        ProbeLog.Info($"CSV: {Path.GetFullPath(csvPath)}");

        if (options.Mode is ProbeMode.CompareHaproxySmoke or ProbeMode.CompareEnvoySmoke
            or ProbeMode.ComparePingoraSmoke)
        {
            var peerPrefix = options.Mode is ProbeMode.CompareHaproxySmoke
                ? "haproxy-reverse-"
                : options.Mode is ProbeMode.CompareEnvoySmoke
                    ? "envoy-reverse-"
                    : "pingora-reverse-";
            var peerPeaks = peakByArm.Where(kv => kv.Key.StartsWith(peerPrefix, StringComparison.Ordinal)).ToList();
            if (peerPeaks.Count > 0 && peerPeaks.All(kv => Median(kv.Value) <= 0))
            {
                ProbeLog.Error(
                    $"All {peerPrefix}* arms reported median_peak_rps=0 — peer likely failed to start or serve traffic.");
                return 1;
            }
        }

        return 0;
    }

    private static void WriteMedianSummary(Dictionary<string, List<double>> peakByArm,
        Dictionary<string, List<long>> rssByArm, Dictionary<string, List<double>> cpuByArm)
    {
        ProbeLog.Info("=== median peaks across repeats ===");
        double? twpH1Tls = null, nginxH1Tls = null, yarpH1Tls = null;
        foreach (var (name, peaks) in peakByArm.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var median = Median(peaks);
            var line = string.Create(CultureInfo.InvariantCulture,
                $"  {name}: median_peak_rps={median:F1} (n={peaks.Count})");
            if (rssByArm.TryGetValue(name, out var rssList) && rssList.Count > 0)
            {
                var medianRss = MedianLong(rssList);
                line += string.Create(CultureInfo.InvariantCulture,
                    $" median_memory_rss_bytes={medianRss}");
            }

            if (cpuByArm.TryGetValue(name, out var cpuList) && cpuList.Count > 0)
            {
                var medianCpu = Median(cpuList);
                line += string.Create(CultureInfo.InvariantCulture,
                    $" median_cpu_avg_pct={medianCpu:F1}");
            }

            ProbeLog.Info(line);
            if (name.Contains("twp-reverse-http1-tls", StringComparison.Ordinal))
                twpH1Tls = median;
            if (name.Contains("nginx-reverse-http1-tls", StringComparison.Ordinal))
                nginxH1Tls = median;
            if (name.Contains("yarp-reverse-http1-tls", StringComparison.Ordinal))
                yarpH1Tls = median;
        }

        if (twpH1Tls is > 0 && nginxH1Tls is > 0)
        {
            var ratio = twpH1Tls.Value / nginxH1Tls.Value;
            ProbeLog.Info($"  TWP÷nginx H1 TLS median ratio={ratio:F3}");
        }

        if (twpH1Tls is > 0 && yarpH1Tls is > 0)
        {
            var ratio = twpH1Tls.Value / yarpH1Tls.Value;
            ProbeLog.Info($"  TWP÷YARP H1 TLS median ratio={ratio:F3}");
        }
    }

    private static readonly HashSet<string> SaturationBlockA = new(StringComparer.Ordinal)
    {
        "origin-direct", "origin-direct-bombardier", "bare-reverse-http1", "nginx-reverse-http1",
        "yarp-reverse-http1", "twp-reverse-http1"
    };

    private static readonly HashSet<string> SaturationBlockB = new(StringComparer.Ordinal)
    {
        "nginx-reverse-http2", "yarp-reverse-http2", "twp-reverse-http2-cleartext"
    };

    private static readonly HashSet<string> SaturationBlockC = new(StringComparer.Ordinal)
    {
        "nginx-reverse-http3-cleartext", "yarp-reverse-http3-cleartext", "twp-reverse-http3-cleartext"
    };

    private static void WriteSaturationSummary(Dictionary<string, List<double>> peakByArm,
        Dictionary<string, List<long>> rssByArm, Dictionary<string, List<double>> cpuByArm)
    {
        ProbeLog.Info("=== saturation control (median peaks) ===");

        WriteSaturationBlockA(peakByArm, rssByArm, cpuByArm);
        WriteSaturationPeerBlock("Block B -- H2 TLS->H1", SaturationBlockB, "yarp-reverse-http2",
            "nginx-reverse-http2", peakByArm, rssByArm, cpuByArm);
        WriteSaturationPeerBlock("Block C -- H3->H1", SaturationBlockC, "yarp-reverse-http3-cleartext",
            "nginx-reverse-http3-cleartext", peakByArm, rssByArm, cpuByArm);
    }

    private static void WriteSaturationBlockA(Dictionary<string, List<double>> peakByArm,
        Dictionary<string, List<long>> rssByArm, Dictionary<string, List<double>> cpuByArm)
    {
        ProbeLog.Info("  --- Block A -- H1 plain ---");
        double? originDirect = null, originBombardier = null;
        var medians = new List<(string Name, double Median)>();
        foreach (var name in SaturationBlockA.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (!peakByArm.TryGetValue(name, out var peaks) || peaks.Count == 0)
                continue;
            var median = Median(peaks);
            medians.Add((name, median));
            ProbeLog.Info(FormatSaturationArmLine(name, median, peaks.Count, rssByArm, cpuByArm));
            if (name.Equals("origin-direct", StringComparison.Ordinal))
                originDirect = median;
            if (name.Equals("origin-direct-bombardier", StringComparison.Ordinal))
                originBombardier = median;
        }

        foreach (var (name, median) in medians)
        {
            if (name.Equals("origin-direct", StringComparison.Ordinal) ||
                name.Equals("origin-direct-bombardier", StringComparison.Ordinal))
                continue;

            if (originDirect is > 0)
            {
                var pct = median * 100.0 / originDirect.Value;
                ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                    $"  {name}: {pct:F1}% of origin-direct"));
            }

            if (originBombardier is > 0)
            {
                var pct = median * 100.0 / originBombardier.Value;
                ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                    $"  {name}: {pct:F1}% of origin-direct-bombardier"));
            }
        }
    }

    private static void WriteSaturationPeerBlock(string title, HashSet<string> blockArms, string yarpArm,
        string nginxArm, Dictionary<string, List<double>> peakByArm, Dictionary<string, List<long>> rssByArm,
        Dictionary<string, List<double>> cpuByArm)
    {
        var present = blockArms
            .Where(n => peakByArm.TryGetValue(n, out var peaks) && peaks.Count > 0)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        if (present.Count == 0)
            return;

        ProbeLog.Info($"  --- {title} ---");
        double? yarpPeak = null, nginxPeak = null;
        var medians = new List<(string Name, double Median)>();
        foreach (var name in present)
        {
            var peaks = peakByArm[name];
            var median = Median(peaks);
            medians.Add((name, median));
            ProbeLog.Info(FormatSaturationArmLine(name, median, peaks.Count, rssByArm, cpuByArm));
            if (name.Equals(yarpArm, StringComparison.Ordinal))
                yarpPeak = median;
            if (name.Equals(nginxArm, StringComparison.Ordinal))
                nginxPeak = median;
        }

        foreach (var (name, median) in medians)
        {
            if (yarpPeak is > 0 && !name.Equals(yarpArm, StringComparison.Ordinal))
            {
                var ratio = median / yarpPeak.Value;
                ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                    $"  {name}: {ratio:F3}× YARP"));
            }

            if (nginxPeak is > 0 && !name.Equals(nginxArm, StringComparison.Ordinal))
            {
                var ratio = median / nginxPeak.Value;
                ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                    $"  {name}: {ratio:F3}× nginx"));
            }
        }
    }

    private static string FormatSaturationArmLine(string name, double medianPeak, int n,
        Dictionary<string, List<long>> rssByArm, Dictionary<string, List<double>> cpuByArm)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"  {name}: median_peak_rps={medianPeak:F1} (n={n})");
        if (rssByArm.TryGetValue(name, out var rssList) && rssList.Count > 0)
        {
            var medianRss = MedianLong(rssList);
            line += string.Create(CultureInfo.InvariantCulture, $" median_memory_rss_bytes={medianRss}");
        }

        if (cpuByArm.TryGetValue(name, out var cpuList) && cpuList.Count > 0)
        {
            var medianCpu = Median(cpuList);
            line += string.Create(CultureInfo.InvariantCulture, $" median_cpu_avg_pct={medianCpu:F1}");
        }

        return line;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(x => x).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 0
            ? (sorted[mid - 1] + sorted[mid]) / 2.0
            : sorted[mid];
    }

    private static long MedianLong(List<long> values)
    {
        var sorted = values.OrderBy(x => x).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 0
            ? (sorted[mid - 1] + sorted[mid]) / 2
            : sorted[mid];
    }

    internal sealed record ArmSpec(string Name, ProbeMode Mode, int? MaxCachedConnections,
        WorkloadOptions? Workload = null, string? PreferredGenerator = null,
        bool EnableHttpInterception = false, bool MutateHttpInterception = false,
        bool BackgroundControlPlaneScrape = false, bool RewriteDiscoveryMidRamp = false,
        bool WarmCacheFirst = false);

    /// <summary>Body size of the <c>compare-bulk</c> rows: well past one pooled buffer.</summary>
    internal const int BulkBodyBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Shipped-CLI H2/H3 reverse arms. Both are ordinary rows now: a <c>forwardHost</c> listener only
    /// offers <c>h2</c>/<c>h3</c> when the origin leg can answer that protocol, which is what
    /// <c>forwardHttps</c> (HTTPS origin, its own ALPN) provides.
    /// </summary>
    private static IReadOnlyList<ArmSpec> CliHttp23Arms(string name, ProbeMode mode) => [new(name, mode, null)];

    private static IReadOnlyList<ArmSpec> HeavierReverseArms(bool nginxAvailable, bool nginxHttp3Available,
        bool haproxyAvailable, bool haproxyHttp3Available, bool envoyAvailable, bool envoyHttp3Available,
        WorkloadOptions workload, string nameSuffix, bool includeHttp3 = true,
        bool includePingoraHttp2ToH1 = false)
    {
        var arms = new List<ArmSpec>
        {
            new($"twp-reverse-http1-tls-{nameSuffix}", ProbeMode.ReverseHttp1Tls, null, workload)
        };
        if (nginxAvailable)
            arms.Add(new($"nginx-reverse-http1-tls-{nameSuffix}", ProbeMode.NginxReverseHttp1Tls, null, workload));
        if (haproxyAvailable)
            arms.Add(new($"haproxy-reverse-http1-tls-{nameSuffix}", ProbeMode.HaproxyReverseHttp1Tls, null, workload));
        if (envoyAvailable)
            arms.Add(new($"envoy-reverse-http1-tls-{nameSuffix}", ProbeMode.EnvoyReverseHttp1Tls, null, workload));
        arms.Add(new($"yarp-reverse-http1-tls-{nameSuffix}", ProbeMode.YarpReverseHttp1Tls, null, workload));
        arms.Add(new($"twp-reverse-http2-cleartext-{nameSuffix}", ProbeMode.ReverseHttp2Cleartext, null, workload));
        if (nginxAvailable)
            arms.Add(new($"nginx-reverse-http2-{nameSuffix}", ProbeMode.NginxReverseHttp2, null, workload));
        if (haproxyAvailable)
            arms.Add(new($"haproxy-reverse-http2-{nameSuffix}", ProbeMode.HaproxyReverseHttp2, null, workload));
        if (envoyAvailable)
            arms.Add(new($"envoy-reverse-http2-{nameSuffix}", ProbeMode.EnvoyReverseHttp2, null, workload));
        arms.Add(new($"yarp-reverse-http2-{nameSuffix}", ProbeMode.YarpReverseHttp2, null, workload));
        if (includePingoraHttp2ToH1)
            arms.Add(new($"pingora-reverse-http2-{nameSuffix}", ProbeMode.PingoraReverseHttp2, null, workload));
        if (includeHttp3)
        {
            arms.Add(new($"twp-reverse-http3-cleartext-{nameSuffix}", ProbeMode.ReverseHttp3Cleartext, null, workload));
            if (nginxHttp3Available)
                arms.Add(new($"nginx-reverse-http3-cleartext-{nameSuffix}", ProbeMode.NginxReverseHttp3Cleartext, null,
                    workload));
            if (haproxyHttp3Available)
                arms.Add(new($"haproxy-reverse-http3-cleartext-{nameSuffix}", ProbeMode.HaproxyReverseHttp3Cleartext,
                    null, workload));
            if (envoyHttp3Available)
                arms.Add(new($"envoy-reverse-http3-cleartext-{nameSuffix}", ProbeMode.EnvoyReverseHttp3Cleartext, null,
                    workload));
            arms.Add(new($"yarp-reverse-http3-cleartext-{nameSuffix}", ProbeMode.YarpReverseHttp3Cleartext, null,
                workload));
        }

        AppendHeavierWire(arms, nameSuffix, workload, "h2c-to-h1", ProbeMode.ReverseH2cToH1,
            ProbeMode.YarpReverseH2cToH1, nginxAvailable ? ProbeMode.NginxReverseH2cToH1 : null,
            haproxyAvailable ? ProbeMode.HaproxyReverseH2cToH1 : null,
            envoyAvailable ? ProbeMode.EnvoyReverseH2cToH1 : null);
        AppendHeavierWire(arms, nameSuffix, workload, "http2-to-h2c", ProbeMode.ReverseHttp2ToH2c,
            ProbeMode.YarpReverseHttp2ToH2c, nginxMode: null,
            haproxyAvailable ? ProbeMode.HaproxyReverseHttp2ToH2c : null,
            envoyAvailable ? ProbeMode.EnvoyReverseHttp2ToH2c : null);
        AppendHeavierWire(arms, nameSuffix, workload, "http2-to-https", ProbeMode.ReverseHttp2,
            ProbeMode.YarpReverseHttp2ToHttps, nginxMode: null,
            haproxyAvailable ? ProbeMode.HaproxyReverseHttp2ToHttps : null,
            envoyAvailable ? ProbeMode.EnvoyReverseHttp2ToHttps : null);
        if (includeHttp3)
        {
            AppendHeavierWire(arms, nameSuffix, workload, "http3-to-http2", ProbeMode.ReverseHttp3ToHttp2,
                ProbeMode.YarpReverseHttp3ToHttp2, nginxMode: null,
                haproxyHttp3Available ? ProbeMode.HaproxyReverseHttp3ToHttp2 : null,
                envoyHttp3Available ? ProbeMode.EnvoyReverseHttp3ToHttp2 : null);
            AppendHeavierWire(arms, nameSuffix, workload, "http3-to-https-http1", ProbeMode.MitmHttp3ToHttp1,
                ProbeMode.YarpReverseHttp3ToHttpsHttp1,
                nginxHttp3Available ? ProbeMode.NginxReverseHttp3ToHttpsHttp1 : null,
                haproxyHttp3Available ? ProbeMode.HaproxyReverseHttp3ToHttpsHttp1 : null,
                envoyHttp3Available ? ProbeMode.EnvoyReverseHttp3ToHttpsHttp1 : null);
        }

        return arms;
    }

    private static void AppendHeavierWire(List<ArmSpec> arms, string nameSuffix, WorkloadOptions workload,
        string stem, ProbeMode twpMode, ProbeMode yarpMode, ProbeMode? nginxMode, ProbeMode? haproxyMode,
        ProbeMode? envoyMode)
    {
        arms.Add(new($"twp-reverse-{stem}-{nameSuffix}", twpMode, null, workload));
        if (nginxMode is { } nm)
            arms.Add(new($"nginx-reverse-{stem}-{nameSuffix}", nm, null, workload));
        if (haproxyMode is { } hm)
            arms.Add(new($"haproxy-reverse-{stem}-{nameSuffix}", hm, null, workload));
        if (envoyMode is { } em)
            arms.Add(new($"envoy-reverse-{stem}-{nameSuffix}", em, null, workload));
        arms.Add(new($"yarp-reverse-{stem}-{nameSuffix}", yarpMode, null, workload));
    }

    private static void AppendComparePeers(List<ArmSpec> arms, string baseName, ProbeMode twpMode, ProbeMode yarpMode,
        ProbeMode? nginxMode, ProbeMode? haproxyMode, ProbeMode? envoyMode,
        bool nginxAvailable, bool haproxyAvailable, bool envoyAvailable,
        int? maxCached = null, WorkloadOptions? workload = null)
    {
        arms.Add(new($"twp-{baseName}", twpMode, maxCached, workload));
        if (nginxAvailable && nginxMode is { } nm)
            arms.Add(new($"nginx-{baseName}", nm, maxCached, workload));
        if (haproxyAvailable && haproxyMode is { } hm)
            arms.Add(new($"haproxy-{baseName}", hm, maxCached, workload));
        if (envoyAvailable && envoyMode is { } em)
            arms.Add(new($"envoy-{baseName}", em, maxCached, workload));
        arms.Add(new($"yarp-{baseName}", yarpMode, maxCached, workload));
    }

    private static void InsertTerminatePeersAfterYarp(List<ArmSpec> arms, ProbeMode yarpMode,
        bool nginxAvailable, string? nginxName, ProbeMode? nginxMode,
        bool haproxyAvailable, string haproxyName, ProbeMode haproxyMode,
        bool envoyAvailable, string envoyName, ProbeMode envoyMode,
        WorkloadOptions? workload = null)
    {
        var i = arms.FindIndex(a => a.Mode == yarpMode);
        if (i < 0)
            return;
        // Insert nginx last among native peers so a macOS nginx wedge cannot take down
        // already-measured TWP/YARP/HAProxy/Envoy rows in the same comparison group.
        var insertAt = i + 1;
        if (haproxyAvailable)
            arms.Insert(insertAt++, new(haproxyName, haproxyMode, null, workload));
        if (envoyAvailable)
            arms.Insert(insertAt++, new(envoyName, envoyMode, null, workload));
        if (nginxAvailable && nginxMode is { } nm && nginxName != null)
            arms.Insert(insertAt, new(nginxName, nm, null, workload));
    }

    private static bool NativeWireAvailable(NativePeerWire wire, bool nginxAvailable, bool haproxyAvailable,
        bool haproxyQuicAvailable, bool envoyAvailable, bool envoyHttp3Available) =>
        wire.Product switch
        {
            // HAProxy 3.2 USE_QUIC is frontend-only; QUIC backends are rejected at config check.
            PeerProduct.Nginx => nginxAvailable,
            PeerProduct.Haproxy => haproxyAvailable
                && wire.Origin != PeerOriginProto.H3
                && (!PeerWire.NeedsQuicBuild(wire) || haproxyQuicAvailable),
            PeerProduct.Envoy => envoyAvailable && (!PeerWire.NeedsQuicBuild(wire) || envoyHttp3Available),
            PeerProduct.Pingora => !PeerWire.NeedsQuicBuild(wire)
                && PingoraHost.ResolvePingoraExecutable() != null,
            _ => false
        };

    private static void InsertNativeRemainderAfterYarp(List<ArmSpec> arms, ProbeMode yarpMode,
        bool nginxAvailable, bool haproxyAvailable, bool envoyAvailable,
        string? nginxName, string? haproxyName, string? envoyName)
    {
        var i = arms.FindIndex(a => a.Mode == yarpMode);
        if (i < 0)
            return;
        var insertAt = i + 1;
        if (haproxyAvailable && haproxyName != null && PeerWire.TryParseName(haproxyName, out var haproxyMode))
            arms.Insert(insertAt++, new(haproxyName, haproxyMode, null));
        if (envoyAvailable && envoyName != null && PeerWire.TryParseName(envoyName, out var envoyMode))
            arms.Insert(insertAt++, new(envoyName, envoyMode, null));
        if (nginxAvailable && nginxName != null && PeerWire.TryParseName(nginxName, out var nginxMode))
            arms.Insert(insertAt, new(nginxName, nginxMode, null));
    }

    private static IReadOnlyList<ArmSpec> ResolveArms(ProbeMode mode, bool nginxAvailable,
        bool nginxHttp3Available = false, bool bombardierAvailable = false,
        bool haproxyAvailable = false, bool haproxyQuicAvailable = false,
        bool envoyAvailable = false, bool envoyHttp3Available = false,
        bool nginxH2cAvailable = false, bool pingoraAvailable = false)
    {
        if (PeerWire.TryGet(mode, out var nativeWire))
            return NativeWireAvailable(nativeWire, nginxAvailable, haproxyAvailable, haproxyQuicAvailable,
                envoyAvailable, envoyHttp3Available)
                ? [new(nativeWire.Name, nativeWire.Mode, null)]
                : [];

        return mode switch
        {
            ProbeMode.OriginDirect => [new("origin-direct", ProbeMode.OriginDirect, null)],
            ProbeMode.OriginDirectH1Tls => [new("origin-direct-h1tls", ProbeMode.OriginDirectH1Tls, null)],
            ProbeMode.OriginDirectH2Tls => [new("origin-direct-h2tls", ProbeMode.OriginDirectH2Tls, null)],
            ProbeMode.OriginDirectH3 => [new("origin-direct-h3", ProbeMode.OriginDirectH3, null)],
            ProbeMode.CompareHandler =>
            [
                new("origin-direct-h1tls", ProbeMode.OriginDirectH1Tls, null),
                new("origin-direct-h2tls", ProbeMode.OriginDirectH2Tls, null),
                new("origin-direct-h3", ProbeMode.OriginDirectH3, null)
            ],
            ProbeMode.CompareSaturation => BuildSaturationArms(nginxAvailable, bombardierAvailable,
                nginxHttp3Available, haproxyAvailable, haproxyQuicAvailable, envoyAvailable, envoyHttp3Available),
            ProbeMode.ReverseHttp1 => [new("twp-reverse-http1", ProbeMode.ReverseHttp1, null)],
            ProbeMode.BareReverseHttp1 => [new("bare-reverse-http1", ProbeMode.BareReverseHttp1, null)],
            ProbeMode.NginxReverseHttp1 => nginxAvailable
                ? [new("nginx-reverse-http1", ProbeMode.NginxReverseHttp1, null)]
                : [],
            ProbeMode.YarpReverseHttp1 => [new("yarp-reverse-http1", ProbeMode.YarpReverseHttp1, null)],
            ProbeMode.HttpsMitm => [new("twp-https-mitm", ProbeMode.HttpsMitm, null)],
            ProbeMode.HttpMitm => [new("twp-http-mitm", ProbeMode.HttpMitm, null)],
            ProbeMode.ReverseHttp1Mitm => [new("twp-reverse-http1-mitm", ProbeMode.ReverseHttp1Mitm, null)],
            ProbeMode.ReverseHttp1Tls => [new("twp-reverse-http1-tls", ProbeMode.ReverseHttp1Tls, null)],
            ProbeMode.ReverseHttp1ToHttps => [new("twp-reverse-http1-to-https", ProbeMode.ReverseHttp1ToHttps, null)],
            ProbeMode.BareReverseHttp1Tls => [new("bare-reverse-http1-tls", ProbeMode.BareReverseHttp1Tls, null)],
            ProbeMode.NginxReverseHttp1Tls => nginxAvailable
                ? [new("nginx-reverse-http1-tls", ProbeMode.NginxReverseHttp1Tls, null)]
                : [],
            ProbeMode.NginxReverseHttp1ToHttps => nginxAvailable
                ? [new("nginx-reverse-http1-to-https", ProbeMode.NginxReverseHttp1ToHttps, null)]
                : [],
            ProbeMode.NginxReverseHttp1TlsToHttps => nginxAvailable
                ? [new("nginx-reverse-http1-tls-to-https", ProbeMode.NginxReverseHttp1TlsToHttps, null)]
                : [],
            ProbeMode.YarpReverseHttp1Tls => [new("yarp-reverse-http1-tls", ProbeMode.YarpReverseHttp1Tls, null)],
            ProbeMode.YarpReverseHttp1ToHttps => [new("yarp-reverse-http1-to-https", ProbeMode.YarpReverseHttp1ToHttps, null)],
            ProbeMode.ReverseHttp2 => [new("twp-reverse-http2", ProbeMode.ReverseHttp2, null)],
            ProbeMode.ReverseHttp2Cleartext =>
                [new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null)],
            ProbeMode.ReverseHttp2ToH2c =>
                [new("twp-reverse-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null)],
            ProbeMode.YarpReverseHttp2ToH2c =>
                [new("yarp-reverse-http2-to-h2c", ProbeMode.YarpReverseHttp2ToH2c, null)],
            ProbeMode.ReverseH2c => [new("twp-reverse-h2c", ProbeMode.ReverseH2c, null)],
            ProbeMode.YarpReverseH2c => [new("yarp-reverse-h2c", ProbeMode.YarpReverseH2c, null)],
            ProbeMode.ReverseH2cToH2c =>
                [new("twp-reverse-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null)],
            ProbeMode.YarpReverseH2cToH2c =>
                [new("yarp-reverse-h2c-to-h2c", ProbeMode.YarpReverseH2cToH2c, null)],
            ProbeMode.ReverseH2cToH1 =>
                [new("twp-reverse-h2c-to-h1", ProbeMode.ReverseH2cToH1, null)],
            ProbeMode.YarpReverseH2cToH1 =>
                [new("yarp-reverse-h2c-to-h1", ProbeMode.YarpReverseH2cToH1, null)],
            ProbeMode.ReverseH2cToH3 =>
                [new("twp-reverse-h2c-to-h3", ProbeMode.ReverseH2cToH3, null)],
            ProbeMode.YarpReverseH2cToH3 =>
                [new("yarp-reverse-h2c-to-h3", ProbeMode.YarpReverseH2cToH3, null)],
            ProbeMode.NginxReverseHttp2 => nginxAvailable
                ? [new("nginx-reverse-http2", ProbeMode.NginxReverseHttp2, null)]
                : [],
            ProbeMode.NginxReverseHttp2ToHttpsHttp1 => nginxAvailable
                ? [new("nginx-reverse-http2-to-https-http1", ProbeMode.NginxReverseHttp2ToHttpsHttp1, null)]
                : [],
            ProbeMode.NginxReverseHttp3Cleartext => nginxHttp3Available
                ? [new("nginx-reverse-http3-cleartext", ProbeMode.NginxReverseHttp3Cleartext, null)]
                : [],
            ProbeMode.NginxReverseHttp3ToHttpsHttp1 => nginxHttp3Available
                ? [new("nginx-reverse-http3-to-https-http1", ProbeMode.NginxReverseHttp3ToHttpsHttp1, null)]
                : [],
            ProbeMode.HaproxyReverseHttp1 => haproxyAvailable
                ? [new("haproxy-reverse-http1", ProbeMode.HaproxyReverseHttp1, null)]
                : [],
            ProbeMode.HaproxyReverseHttp1Tls => haproxyAvailable
                ? [new("haproxy-reverse-http1-tls", ProbeMode.HaproxyReverseHttp1Tls, null)]
                : [],
            ProbeMode.HaproxyReverseHttp1ToHttps => haproxyAvailable
                ? [new("haproxy-reverse-http1-to-https", ProbeMode.HaproxyReverseHttp1ToHttps, null)]
                : [],
            ProbeMode.HaproxyReverseHttp1TlsToHttps => haproxyAvailable
                ? [new("haproxy-reverse-http1-tls-to-https", ProbeMode.HaproxyReverseHttp1TlsToHttps, null)]
                : [],
            ProbeMode.HaproxyReverseHttp2 => haproxyAvailable
                ? [new("haproxy-reverse-http2", ProbeMode.HaproxyReverseHttp2, null)]
                : [],
            ProbeMode.HaproxyReverseHttp2ToHttpsHttp1 => haproxyAvailable
                ? [new("haproxy-reverse-http2-to-https-http1", ProbeMode.HaproxyReverseHttp2ToHttpsHttp1, null)]
                : [],
            ProbeMode.HaproxyReverseHttp3Cleartext => haproxyQuicAvailable
                ? [new("haproxy-reverse-http3-cleartext", ProbeMode.HaproxyReverseHttp3Cleartext, null)]
                : [],
            ProbeMode.HaproxyReverseHttp3ToHttpsHttp1 => haproxyQuicAvailable
                ? [new("haproxy-reverse-http3-to-https-http1", ProbeMode.HaproxyReverseHttp3ToHttpsHttp1, null)]
                : [],
            ProbeMode.EnvoyReverseHttp1 => envoyAvailable
                ? [new("envoy-reverse-http1", ProbeMode.EnvoyReverseHttp1, null)]
                : [],
            ProbeMode.EnvoyReverseHttp1Tls => envoyAvailable
                ? [new("envoy-reverse-http1-tls", ProbeMode.EnvoyReverseHttp1Tls, null)]
                : [],
            ProbeMode.EnvoyReverseHttp1ToHttps => envoyAvailable
                ? [new("envoy-reverse-http1-to-https", ProbeMode.EnvoyReverseHttp1ToHttps, null)]
                : [],
            ProbeMode.EnvoyReverseHttp1TlsToHttps => envoyAvailable
                ? [new("envoy-reverse-http1-tls-to-https", ProbeMode.EnvoyReverseHttp1TlsToHttps, null)]
                : [],
            ProbeMode.EnvoyReverseHttp2 => envoyAvailable
                ? [new("envoy-reverse-http2", ProbeMode.EnvoyReverseHttp2, null)]
                : [],
            ProbeMode.EnvoyReverseHttp2ToHttpsHttp1 => envoyAvailable
                ? [new("envoy-reverse-http2-to-https-http1", ProbeMode.EnvoyReverseHttp2ToHttpsHttp1, null)]
                : [],
            ProbeMode.EnvoyReverseHttp3Cleartext => envoyHttp3Available
                ? [new("envoy-reverse-http3-cleartext", ProbeMode.EnvoyReverseHttp3Cleartext, null)]
                : [],
            ProbeMode.EnvoyReverseHttp3ToHttpsHttp1 => envoyHttp3Available
                ? [new("envoy-reverse-http3-to-https-http1", ProbeMode.EnvoyReverseHttp3ToHttpsHttp1, null)]
                : [],
            ProbeMode.CompareNginxHttps => BuildNginxHttpsArms(nginxAvailable, nginxHttp3Available),
            ProbeMode.CompareHaproxySmoke => BuildHaproxySmokeArms(haproxyAvailable, haproxyQuicAvailable),
            ProbeMode.CompareEnvoySmoke => BuildEnvoySmokeArms(envoyAvailable, envoyHttp3Available),
            ProbeMode.ComparePingoraSmoke => BuildPingoraSmokeArms(),
            ProbeMode.YarpReverseHttp2 => [new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null)],
            ProbeMode.ReverseHttp3 => [new("twp-reverse-http3", ProbeMode.ReverseHttp3, null)],
            ProbeMode.ReverseHttp3Cleartext =>
                [new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null)],
            ProbeMode.YarpReverseHttp3Cleartext =>
                [new("yarp-reverse-http3-cleartext", ProbeMode.YarpReverseHttp3Cleartext, null)],
            ProbeMode.ReverseHttp11ToHttp2 =>
                [new("twp-reverse-http11-to-http2", ProbeMode.ReverseHttp11ToHttp2, null)],
            ProbeMode.YarpReverseHttp11ToHttp2 =>
                [new("yarp-reverse-http11-to-http2", ProbeMode.YarpReverseHttp11ToHttp2, null)],
            ProbeMode.ReverseHttp1ToHttp3 =>
                [new("twp-reverse-http1-to-http3", ProbeMode.ReverseHttp1ToHttp3, null)],
            ProbeMode.YarpReverseHttp1ToHttp3 =>
                [new("yarp-reverse-http1-to-http3", ProbeMode.YarpReverseHttp1ToHttp3, null)],
            ProbeMode.ReverseHttp2ToHttp3 =>
                [new("twp-reverse-http2-to-http3", ProbeMode.ReverseHttp2ToHttp3, null)],
            ProbeMode.YarpReverseHttp2ToHttp3 =>
                [new("yarp-reverse-http2-to-http3", ProbeMode.YarpReverseHttp2ToHttp3, null)],
            ProbeMode.ReverseHttp3ToHttp2 =>
                [new("twp-reverse-http3-to-http2", ProbeMode.ReverseHttp3ToHttp2, null)],
            ProbeMode.YarpReverseHttp3ToHttp2 =>
                [new("yarp-reverse-http3-to-http2", ProbeMode.YarpReverseHttp3ToHttp2, null)],
            ProbeMode.ReverseHttp3ToH2c =>
                [new("twp-reverse-http3-to-h2c", ProbeMode.ReverseHttp3ToH2c, null)],
            ProbeMode.YarpReverseHttp3ToH2c =>
                [new("yarp-reverse-http3-to-h2c", ProbeMode.YarpReverseHttp3ToH2c, null)],
            ProbeMode.ReverseHttp1ToH2c =>
                [new("twp-reverse-http1-to-h2c", ProbeMode.ReverseHttp1ToH2c, null)],
            ProbeMode.YarpReverseHttp1ToH2c =>
                [new("yarp-reverse-http1-to-h2c", ProbeMode.YarpReverseHttp1ToH2c, null)],
            ProbeMode.ReverseHttp1PlainToH2c =>
                [new("twp-reverse-http1-plain-to-h2c", ProbeMode.ReverseHttp1PlainToH2c, null)],
            ProbeMode.YarpReverseHttp1PlainToH2c =>
                [new("yarp-reverse-http1-plain-to-h2c", ProbeMode.YarpReverseHttp1PlainToH2c, null)],
            ProbeMode.ReverseHttp1PlainToHttp2 =>
                [new("twp-reverse-http1-plain-to-http2", ProbeMode.ReverseHttp1PlainToHttp2, null)],
            ProbeMode.YarpReverseHttp1PlainToHttp2 =>
                [new("yarp-reverse-http1-plain-to-http2", ProbeMode.YarpReverseHttp1PlainToHttp2, null)],
            ProbeMode.ReverseHttp1PlainToHttp3 =>
                [new("twp-reverse-http1-plain-to-http3", ProbeMode.ReverseHttp1PlainToHttp3, null)],
            ProbeMode.YarpReverseHttp1PlainToHttp3 =>
                [new("yarp-reverse-http1-plain-to-http3", ProbeMode.YarpReverseHttp1PlainToHttp3, null)],
            ProbeMode.ReverseH2cToHttps =>
                [new("twp-reverse-h2c-to-https", ProbeMode.ReverseH2cToHttps, null)],
            ProbeMode.YarpReverseH2cToHttps =>
                [new("yarp-reverse-h2c-to-https", ProbeMode.YarpReverseH2cToHttps, null)],
            ProbeMode.YarpReverseHttp1TlsToHttps =>
                [new("yarp-reverse-http1-tls-to-https", ProbeMode.YarpReverseHttp1TlsToHttps, null)],
            ProbeMode.YarpReverseHttp2ToHttpsHttp1 =>
                [new("yarp-reverse-http2-to-https-http1", ProbeMode.YarpReverseHttp2ToHttpsHttp1, null)],
            ProbeMode.YarpReverseHttp3ToHttpsHttp1 =>
                [new("yarp-reverse-http3-to-https-http1", ProbeMode.YarpReverseHttp3ToHttpsHttp1, null)],
            ProbeMode.YarpReverseHttp3ToHttp3 =>
                [new("yarp-reverse-http3-to-http3", ProbeMode.YarpReverseHttp3ToHttp3, null)],
            ProbeMode.ExplicitHttp1Multi =>
                [new("twp-explicit-http1-multi", ProbeMode.ExplicitHttp1Multi, null)],
            ProbeMode.ExplicitHttp2Multi =>
                [new("twp-explicit-http2-multi", ProbeMode.ExplicitHttp2Multi, null)],
            ProbeMode.MitmHttp2ToHttp1 =>
                [new("twp-mitm-http2-to-http1", ProbeMode.MitmHttp2ToHttp1, null)],
            ProbeMode.MitmHttp3ToHttp1 =>
                [new("twp-mitm-http3-to-http1", ProbeMode.MitmHttp3ToHttp1, null)],
            ProbeMode.Compare => BuildCompareArms(nginxAvailable, haproxyAvailable, envoyAvailable),
            ProbeMode.CompareHttp2 => BuildCompareHttp2Arms(nginxAvailable, haproxyAvailable, envoyAvailable),
            ProbeMode.CompareTls => BuildCompareTlsArms(nginxAvailable, haproxyAvailable, envoyAvailable),
            ProbeMode.CompareTerminate => BuildCompareTerminateArms(nginxAvailable, nginxHttp3Available,
                haproxyAvailable, haproxyQuicAvailable, envoyAvailable, envoyHttp3Available),
            ProbeMode.CompareSame => BuildCompareSameArms(nginxAvailable, haproxyAvailable, envoyAvailable),
            ProbeMode.CompareBridges =>
            [
                new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null),
                new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null),
                new("twp-reverse-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null),
                new("yarp-reverse-http2-to-h2c", ProbeMode.YarpReverseHttp2ToH2c, null),
                new("twp-reverse-h2c-to-h1", ProbeMode.ReverseH2cToH1, null),
                new("yarp-reverse-h2c-to-h1", ProbeMode.YarpReverseH2cToH1, null),
                new("twp-reverse-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null),
                new("yarp-reverse-h2c-to-h2c", ProbeMode.YarpReverseH2cToH2c, null),
                new("twp-reverse-h2c-to-https", ProbeMode.ReverseH2cToHttps, null),
                new("yarp-reverse-h2c-to-https", ProbeMode.YarpReverseH2cToHttps, null),
                new("twp-reverse-h2c-to-h3", ProbeMode.ReverseH2cToH3, null),
                new("yarp-reverse-h2c-to-h3", ProbeMode.YarpReverseH2cToH3, null),
                new("twp-reverse-http11-to-http2", ProbeMode.ReverseHttp11ToHttp2, null),
                new("yarp-reverse-http11-to-http2", ProbeMode.YarpReverseHttp11ToHttp2, null),
                new("twp-reverse-http1-to-h2c", ProbeMode.ReverseHttp1ToH2c, null),
                new("yarp-reverse-http1-to-h2c", ProbeMode.YarpReverseHttp1ToH2c, null),
                new("twp-reverse-http1-plain-to-h2c", ProbeMode.ReverseHttp1PlainToH2c, null),
                new("yarp-reverse-http1-plain-to-h2c", ProbeMode.YarpReverseHttp1PlainToH2c, null),
                new("twp-reverse-http1-plain-to-http2", ProbeMode.ReverseHttp1PlainToHttp2, null),
                new("yarp-reverse-http1-plain-to-http2", ProbeMode.YarpReverseHttp1PlainToHttp2, null),
                new("twp-reverse-http1-plain-to-http3", ProbeMode.ReverseHttp1PlainToHttp3, null),
                new("yarp-reverse-http1-plain-to-http3", ProbeMode.YarpReverseHttp1PlainToHttp3, null),
                new("twp-reverse-http1-to-http3", ProbeMode.ReverseHttp1ToHttp3, null),
                new("yarp-reverse-http1-to-http3", ProbeMode.YarpReverseHttp1ToHttp3, null),
                new("twp-reverse-http2-to-http3", ProbeMode.ReverseHttp2ToHttp3, null),
                new("yarp-reverse-http2-to-http3", ProbeMode.YarpReverseHttp2ToHttp3, null),
                new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null),
                new("yarp-reverse-http3-cleartext", ProbeMode.YarpReverseHttp3Cleartext, null),
                ..(nginxHttp3Available
                    ? new ArmSpec[]
                    {
                        new("nginx-reverse-http3-cleartext", ProbeMode.NginxReverseHttp3Cleartext, null)
                    }
                    : []),
                ..(haproxyQuicAvailable
                    ? new ArmSpec[]
                    {
                        new("haproxy-reverse-http3-cleartext", ProbeMode.HaproxyReverseHttp3Cleartext, null)
                    }
                    : []),
                ..(envoyHttp3Available
                    ? new ArmSpec[]
                    {
                        new("envoy-reverse-http3-cleartext", ProbeMode.EnvoyReverseHttp3Cleartext, null)
                    }
                    : []),
                new("twp-reverse-http3-to-h2c", ProbeMode.ReverseHttp3ToH2c, null),
                new("yarp-reverse-http3-to-h2c", ProbeMode.YarpReverseHttp3ToH2c, null),
                new("twp-reverse-http3-to-http2", ProbeMode.ReverseHttp3ToHttp2, null),
                new("yarp-reverse-http3-to-http2", ProbeMode.YarpReverseHttp3ToHttp2, null),
                new("yarp-reverse-http3-to-http3", ProbeMode.YarpReverseHttp3ToHttp3, null)
            ],
            ProbeMode.CompareHttp3Cleartext => BuildCompareHttp3CleartextArms(nginxAvailable, nginxHttp3Available,
                haproxyAvailable, haproxyQuicAvailable, envoyAvailable, envoyHttp3Available),
            ProbeMode.CompareMitm =>
            [
                ..BuildMitmArms(),
                ..BuildMitmFullArms()
            ],
            ProbeMode.CompareMatrix => BuildFullMatrixArms(nginxAvailable, nginxHttp3Available, haproxyAvailable,
                haproxyQuicAvailable, envoyAvailable, envoyHttp3Available),
            ProbeMode.CompareEditions => BuildEditionArms(),
            ProbeMode.TwpCliReverseHttp1 => [new("twp-cli-reverse-http1", ProbeMode.TwpCliReverseHttp1, null)],
            ProbeMode.TwpCliReverseHttp1Tls =>
                [new("twp-cli-reverse-http1-tls", ProbeMode.TwpCliReverseHttp1Tls, null)],
            ProbeMode.TwpCliReverseHttp1Route =>
                [new("twp-cli-reverse-http1-route", ProbeMode.TwpCliReverseHttp1Route, null)],
            ProbeMode.TwpCliPlusBaseHttp1 =>
                [new("twp-cli-plus-base-http1", ProbeMode.TwpCliPlusBaseHttp1, null)],
            ProbeMode.TwpCliPlusCacheHttp1 =>
                [new("twp-cli-plus-cache-http1", ProbeMode.TwpCliPlusCacheHttp1, null)],
            ProbeMode.TwpCliInterceptHttp1 =>
                [new("twp-cli-intercept-http1", ProbeMode.TwpCliInterceptHttp1, null)],
            ProbeMode.TwpCliPlusWafHttp1 =>
                [new("twp-cli-plus-waf-http1", ProbeMode.TwpCliPlusWafHttp1, null)],
            ProbeMode.TwpCliPlusWafScreenHttp1 =>
                [new("twp-cli-plus-waf-screen-http1", ProbeMode.TwpCliPlusWafScreenHttp1, null)],
            ProbeMode.TwpCliPlusCidrHttp1 =>
                [new("twp-cli-plus-cidr-http1", ProbeMode.TwpCliPlusCidrHttp1, null)],
            ProbeMode.TwpCliPlusJwtHttp1 =>
                [new("twp-cli-plus-jwt-http1", ProbeMode.TwpCliPlusJwtHttp1, null)],
            ProbeMode.TwpCliPlusRateLimitHttp1 =>
                [new("twp-cli-plus-ratelimit-http1", ProbeMode.TwpCliPlusRateLimitHttp1, null)],
            ProbeMode.TwpCliPlusFleetRateLimitHttp1 =>
                [new("twp-cli-plus-fleet-ratelimit-http1", ProbeMode.TwpCliPlusFleetRateLimitHttp1, null)],
            ProbeMode.TwpCliPlusManagerAgentHttp1 =>
                [new("twp-cli-plus-manager-agent-http1", ProbeMode.TwpCliPlusManagerAgentHttp1, null)],
            ProbeMode.TwpCliPlusResilienceHttp1 =>
                [new("twp-cli-plus-resilience-http1", ProbeMode.TwpCliPlusResilienceHttp1, null)],
            ProbeMode.TwpCliPlusDiscoveryFileHttp1 =>
                [new("twp-cli-plus-discovery-file-http1", ProbeMode.TwpCliPlusDiscoveryFileHttp1, null,
                    RewriteDiscoveryMidRamp: true)],
            ProbeMode.TwpCliPlusMetricsScrapeHttp1 =>
                [new("twp-cli-plus-metrics-scrape-http1", ProbeMode.TwpCliPlusMetricsScrapeHttp1, null,
                    BackgroundControlPlaneScrape: true)],
            ProbeMode.TwpCliPlusCacheHitHttp1 =>
                [new("twp-cli-plus-cache-hit-http1", ProbeMode.TwpCliPlusCacheHitHttp1, null,
                    WarmCacheFirst: true)],
            ProbeMode.TwpCliPlusCorsHttp1 =>
                [new("twp-cli-plus-cors-http1", ProbeMode.TwpCliPlusCorsHttp1, null)],
            ProbeMode.TwpCliPlusCircuitHttp1 =>
                [new("twp-cli-plus-circuit-http1", ProbeMode.TwpCliPlusCircuitHttp1, null)],
            ProbeMode.TwpCliPlusRetryHttp1 =>
                [new("twp-cli-plus-retry-http1", ProbeMode.TwpCliPlusRetryHttp1, null)],
            ProbeMode.TwpCliStaticHttp1 =>
                [new("twp-cli-static-http1", ProbeMode.TwpCliStaticHttp1, null)],
            ProbeMode.TwpCliLoggingHttp1 =>
                [new("twp-cli-logging-http1", ProbeMode.TwpCliLoggingHttp1, null)],
            ProbeMode.TwpCliLbLeastTimeHttp1 =>
                [new("twp-cli-lb-leasttime-http1", ProbeMode.TwpCliLbLeastTimeHttp1, null)],
            ProbeMode.TwpCliDialectTwpHttp1 =>
                [new("twp-cli-dialect-twp-http1", ProbeMode.TwpCliDialectTwpHttp1, null)],
            ProbeMode.TwpCliPoliciesHttp1 =>
                [new("twp-cli-policies-http1", ProbeMode.TwpCliPoliciesHttp1, null)],
            ProbeMode.TwpCliMirrorHttp1 =>
                [new("twp-cli-mirror-http1", ProbeMode.TwpCliMirrorHttp1, null)],
            ProbeMode.TwpCliClusterClientHttp1 =>
                [new("twp-cli-cluster-client-http1", ProbeMode.TwpCliClusterClientHttp1, null)],
            ProbeMode.TwpCliRetryHttp1 =>
                [new("twp-cli-retry-http1", ProbeMode.TwpCliRetryHttp1, null)],
            ProbeMode.TwpCliConnCapHttp1 =>
                [new("twp-cli-conncap-http1", ProbeMode.TwpCliConnCapHttp1, null)],
            ProbeMode.TwpCliExtAuthHttp1 =>
                [new("twp-cli-extauth-http1", ProbeMode.TwpCliExtAuthHttp1, null)],
            ProbeMode.TwpCliScriptLuaNoopHttp1 =>
                [new("twp-cli-script-lua-noop-http1", ProbeMode.TwpCliScriptLuaNoopHttp1, null)],
            ProbeMode.TwpCliScriptLuaHeaderHttp1 =>
                [new("twp-cli-script-lua-header-http1", ProbeMode.TwpCliScriptLuaHeaderHttp1, null)],
            ProbeMode.TwpCliScriptWasmNoopHttp1 =>
                [new("twp-cli-script-wasm-noop-http1", ProbeMode.TwpCliScriptWasmNoopHttp1, null)],
            ProbeMode.TwpCliSlowUpstreamHttp1 =>
                [new("twp-cli-slow-upstream-http1", ProbeMode.TwpCliSlowUpstreamHttp1, null)],
            ProbeMode.TwpCliScriptLuaSlowUpstreamHttp1 =>
                [new("twp-cli-script-lua-slow-upstream-http1", ProbeMode.TwpCliScriptLuaSlowUpstreamHttp1, null)],
            ProbeMode.TwpCliScript1In50Http1 =>
                [new("twp-cli-script-1in50-http1", ProbeMode.TwpCliScript1In50Http1, null)],
            ProbeMode.TwpCliPluginDotNetNoopHttp1 =>
                [new("twp-cli-plugin-dotnet-noop-http1", ProbeMode.TwpCliPluginDotNetNoopHttp1, null)],
            ProbeMode.TwpCliGeoHttp1 =>
                [new("twp-cli-geo-http1", ProbeMode.TwpCliGeoHttp1, null)],
            ProbeMode.TwpCliCompressH2H2 =>
                [new("twp-cli-compress-h2-h2", ProbeMode.TwpCliCompressH2H2, null)],
            ProbeMode.TwpCliCompressH3 =>
                [new("twp-cli-compress-h3", ProbeMode.TwpCliCompressH3, null)],
            ProbeMode.TwpCliHealthGrpcHttp1 =>
                [new("twp-cli-health-grpc-http1", ProbeMode.TwpCliHealthGrpcHttp1, null)],
            ProbeMode.TwpCliZoneAwareHttp1 =>
                [new("twp-cli-zoneaware-http1", ProbeMode.TwpCliZoneAwareHttp1, null)],
            ProbeMode.TwpCliTcpTlsTerm =>
                [new("twp-cli-tcp-tlsterm", ProbeMode.TwpCliTcpTlsTerm, null)],
            ProbeMode.TwpWsH3 =>
                [new("twp-ws-h3", ProbeMode.TwpWsH3, null)],
            ProbeMode.TwpCliCompressZstdHttp1 =>
                [new("twp-cli-compress-zstd-http1", ProbeMode.TwpCliCompressZstdHttp1, null)],
            ProbeMode.TwpCliOverloadHttp1 =>
                [new("twp-cli-overload-http1", ProbeMode.TwpCliOverloadHttp1, null)],
            ProbeMode.TwpCliHotRestartHttp1 =>
                [new("twp-cli-hotrestart-http1", ProbeMode.TwpCliHotRestartHttp1, null)],
            // Harness-complete but product-blocked: `titanium run` with a forwardHost listener
            // advertises h2/h3 via ALPN and then serves HTTP/1 bytes, so a real client aborts with
            // PROTOCOL_ERROR and the arm measures 0 RPS. Off by default; see CliHttp23Arms.
            ProbeMode.TwpCliReverseHttp2 => CliHttp23Arms("twp-cli-reverse-http2", ProbeMode.TwpCliReverseHttp2),
            ProbeMode.TwpCliReverseHttp3Cleartext =>
                CliHttp23Arms("twp-cli-reverse-http3-cleartext", ProbeMode.TwpCliReverseHttp3Cleartext),
            ProbeMode.TwpCliMutualTlsHttp1 =>
                [new("twp-cli-mtls-http1", ProbeMode.TwpCliMutualTlsHttp1, null)],
            ProbeMode.TwpCliPlusJwtRateLimitHttp1 =>
                [new("twp-cli-jwt-ratelimit-http1", ProbeMode.TwpCliPlusJwtRateLimitHttp1, null)],
            ProbeMode.TwpCliAccessLogJson =>
                [new("twp-cli-accesslog-json-http1", ProbeMode.TwpCliAccessLogJson, null)],
            ProbeMode.CompareProduct =>
            [
                ..BuildFullMatrixArms(nginxAvailable, nginxHttp3Available, haproxyAvailable, haproxyQuicAvailable,
                    envoyAvailable, envoyHttp3Available),
                ..BuildMitmArms(),
                ..BuildMitmFullArms()
            ],
            ProbeMode.CompareProductSmoke => BuildProductSmokeArms(haproxyAvailable, envoyAvailable, nginxH2cAvailable),
            ProbeMode.CompareSpot => BuildSpotArms(),
            ProbeMode.CompareCeiling => BuildCompareCeilingArms(nginxAvailable, haproxyAvailable, envoyAvailable),
            ProbeMode.CompareBodies =>
            [
                ..HeavierReverseArms(nginxAvailable, nginxHttp3Available, haproxyAvailable, haproxyQuicAvailable,
                    envoyAvailable, envoyHttp3Available, WorkloadOptions.ForBodyGet(64 * 1024), "body64k"),
                ..HeavierReverseArms(nginxAvailable, nginxHttp3Available, haproxyAvailable, haproxyQuicAvailable,
                    envoyAvailable, envoyHttp3Available, WorkloadOptions.ForBodyGet(256 * 1024), "body256k",
                    includePingoraHttp2ToH1: pingoraAvailable)
            ],
            ProbeMode.ComparePost =>
                HeavierReverseArms(nginxAvailable, nginxHttp3Available, haproxyAvailable, haproxyQuicAvailable,
                    envoyAvailable, envoyHttp3Available, WorkloadOptions.ForPost(64 * 1024, 64 * 1024), "post64k"),
            ProbeMode.CompareLossy =>
            [
                ..HeavierReverseArms(nginxAvailable, nginxHttp3Available, haproxyAvailable, haproxyQuicAvailable,
                    envoyAvailable, envoyHttp3Available,
                    WorkloadOptions.ForLossy(64 * 1024, 5, 1.0), "lossy"),
                new("twp-reverse-http2-cleartext-lossy-streamcap8", ProbeMode.ReverseHttp2Cleartext, null,
                    WorkloadOptions.ForLossy(64 * 1024, 5, 1.0, streamCap8: true)),
                new("twp-reverse-h2c-to-h1-lossy-streamcap8", ProbeMode.ReverseH2cToH1, null,
                    WorkloadOptions.ForLossy(64 * 1024, 5, 1.0, streamCap8: true))
            ],
            ProbeMode.CompareTlsCost => BuildTlsCostArms(nginxAvailable, haproxyAvailable, envoyAvailable),
            ProbeMode.CompareArch => BuildArchArms(nginxAvailable, nginxHttp3Available, haproxyAvailable,
                haproxyQuicAvailable, envoyAvailable, envoyHttp3Available),
            ProbeMode.CompareGrpc => BuildCompareGrpcArms(nginxAvailable, haproxyAvailable, envoyAvailable,
                pingoraAvailable),
            ProbeMode.CompareBulk => BuildBulkArms(haproxyAvailable, envoyAvailable, pingoraAvailable),
            ProbeMode.CompareSse => BuildSseArms(nginxAvailable, haproxyAvailable, envoyAvailable),
            ProbeMode.CompareHeaders => BuildHeaderArms(nginxAvailable, haproxyAvailable, envoyAvailable),
            ProbeMode.Socks4Tunnel =>
                [new("twp-socks4-tunnel", ProbeMode.Socks4Tunnel, null, WorkloadOptions.ForTunnel(TunnelKind.Socks4))],
            ProbeMode.TwpCliSocks4Tunnel =>
                [new("twp-cli-socks4-tunnel", ProbeMode.TwpCliSocks4Tunnel, null, WorkloadOptions.ForTunnel(TunnelKind.Socks4))],
            ProbeMode.ForwardHttp1 => [new("twp-forward-http1", ProbeMode.ForwardHttp1, null)],
            ProbeMode.TwpCliForwardHttp1 => [new("twp-cli-forward-http1", ProbeMode.TwpCliForwardHttp1, null)],
            ProbeMode.ForwardHttps => [new("twp-forward-https", ProbeMode.ForwardHttps, null)],
            ProbeMode.TwpCliForwardHttps => [new("twp-cli-forward-https", ProbeMode.TwpCliForwardHttps, null)],
            ProbeMode.UpstreamChainHttp1 => [new("twp-upstream-chain-http1", ProbeMode.UpstreamChainHttp1, null)],
            ProbeMode.TwpCliUpstreamChainHttp1 =>
                [new("twp-cli-upstream-chain-http1", ProbeMode.TwpCliUpstreamChainHttp1, null)],
            ProbeMode.CompareTunnels => BuildTunnelArms(),
            ProbeMode.CompareScale => BuildScaleArms(),
            ProbeMode.CompareManagedVsPlatform => BuildManagedVsPlatformArms(),
            ProbeMode.CompareCli => BuildCliParityArms(),
            ProbeMode.CompareWsH1Tls => BuildCompareWsH1TlsArms(nginxAvailable, haproxyAvailable, envoyAvailable),
            ProbeMode.CompareWsH2 => BuildCompareWsH2Arms(haproxyAvailable, envoyAvailable),
            ProbeMode.YarpReverseHttp2ToHttps =>
                [new("yarp-reverse-http2-to-https", ProbeMode.YarpReverseHttp2ToHttps, null)],
            ProbeMode.NginxReverseGrpc => nginxAvailable
                ? [new("nginx-grpc-http2", ProbeMode.NginxReverseGrpc, null, WorkloadOptions.ForGrpc())]
                : [],
            ProbeMode.ExplicitPoolSweep =>
            [
                new("twp-explicit-http1-multi-c4", ProbeMode.ExplicitHttp1Multi, 4),
                new("twp-explicit-http1-multi-c32", ProbeMode.ExplicitHttp1Multi, 32),
                new("twp-explicit-http1-multi-c128", ProbeMode.ExplicitHttp1Multi, 128)
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }

    /// <summary>
    /// gRPC Echo: unary, server-stream (eight 64 KiB messages plus trailers), and duplex streaming,
    /// each over H2 TLS→H2 TLS (all products) and H2 TLS→h2c (every product with an H2 upstream).
    /// </summary>
    internal static IReadOnlyList<ArmSpec> BuildCompareGrpcArms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable, bool pingoraAvailable = false)
    {
        var grpc = WorkloadOptions.ForGrpc();
        var arms = new List<ArmSpec>
        {
            new("twp-grpc-http2", ProbeMode.ReverseHttp2, null, grpc),
            new("yarp-grpc-http2", ProbeMode.YarpReverseHttp2ToHttps, null, grpc)
        };
        if (nginxAvailable)
            arms.Add(new("nginx-grpc-http2", ProbeMode.NginxReverseGrpc, null, grpc));
        if (haproxyAvailable)
            arms.Add(new("haproxy-grpc-http2", ProbeMode.HaproxyReverseHttp2ToHttps, null, grpc));
        if (envoyAvailable)
            arms.Add(new("envoy-grpc-http2", ProbeMode.EnvoyReverseHttp2ToHttps, null, grpc));
        if (pingoraAvailable)
            arms.Add(new("pingora-grpc-http2", ProbeMode.PingoraReverseHttp2ToHttps, null, grpc));

        // H2 TLS → h2c mesh (edge TLS, cleartext H2 origin). nginx: no H2 upstream.
        arms.Add(new("twp-grpc-h2c", ProbeMode.ReverseHttp2ToH2c, null, grpc));
        arms.Add(new("yarp-grpc-h2c", ProbeMode.YarpReverseHttp2ToH2c, null, grpc));
        if (haproxyAvailable)
            arms.Add(new("haproxy-grpc-h2c", ProbeMode.HaproxyReverseHttp2ToH2c, null, grpc));
        if (envoyAvailable)
            arms.Add(new("envoy-grpc-h2c", ProbeMode.EnvoyReverseHttp2ToH2c, null, grpc));
        if (pingoraAvailable)
            arms.Add(new("pingora-grpc-h2c", ProbeMode.PingoraReverseHttp2ToH2c, null, grpc));

        AppendGrpcStreamingArms(arms, haproxyAvailable, envoyAvailable, pingoraAvailable, serverStream: true);
        AppendGrpcStreamingArms(arms, haproxyAvailable, envoyAvailable, pingoraAvailable, serverStream: false);
        return arms;
    }

    /// <summary>
    /// Streaming gRPC rows: one long-lived H2 stream with 64 KiB messages and trailing metadata, on
    /// both the H2 TLS origin and the h2c origin.
    /// </summary>
    private static void AppendGrpcStreamingArms(List<ArmSpec> arms, bool haproxyAvailable, bool envoyAvailable,
        bool pingoraAvailable, bool serverStream)
    {
        var shape = serverStream ? "server-stream" : "bidi-stream";
        var workload = serverStream
            ? WorkloadOptions.ForGrpcServerStream()
            : WorkloadOptions.ForGrpcBidiStream();

        arms.Add(new($"twp-grpc-{shape}-http2", ProbeMode.ReverseHttp2, null, workload));
        arms.Add(new($"yarp-grpc-{shape}-http2", ProbeMode.YarpReverseHttp2ToHttps, null, workload));
        if (haproxyAvailable)
            arms.Add(new($"haproxy-grpc-{shape}-http2", ProbeMode.HaproxyReverseHttp2ToHttps, null, workload));
        if (envoyAvailable)
            arms.Add(new($"envoy-grpc-{shape}-http2", ProbeMode.EnvoyReverseHttp2ToHttps, null, workload));
        if (pingoraAvailable)
            arms.Add(new($"pingora-grpc-{shape}-http2", ProbeMode.PingoraReverseHttp2ToHttps, null, workload));

        arms.Add(new($"twp-grpc-{shape}-h2c", ProbeMode.ReverseHttp2ToH2c, null, workload));
        arms.Add(new($"yarp-grpc-{shape}-h2c", ProbeMode.YarpReverseHttp2ToH2c, null, workload));
        if (haproxyAvailable)
            arms.Add(new($"haproxy-grpc-{shape}-h2c", ProbeMode.HaproxyReverseHttp2ToH2c, null, workload));
        if (envoyAvailable)
            arms.Add(new($"envoy-grpc-{shape}-h2c", ProbeMode.EnvoyReverseHttp2ToH2c, null, workload));
        if (pingoraAvailable)
            arms.Add(new($"pingora-grpc-{shape}-h2c", ProbeMode.PingoraReverseHttp2ToH2c, null, workload));
    }

    /// <summary>WebSocket echo @ H1 TLS→H1 TLS (dual-TLS / proxy_ssl style).</summary>
    private static IReadOnlyList<ArmSpec> BuildCompareWsH1TlsArms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable)
    {
        var ws = WorkloadOptions.ForWebSocket();
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1-tls-duplex-ws-h1tls", ProbeMode.ReverseHttp1Mitm, null, ws),
            new("yarp-reverse-http1-tls-duplex-ws-h1tls", ProbeMode.YarpReverseHttp1TlsToHttps, null, ws)
        };
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http1-tls-duplex-ws-h1tls", ProbeMode.NginxReverseHttp1TlsToHttps, null, ws));
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http1-tls-duplex-ws-h1tls", ProbeMode.HaproxyReverseHttp1TlsToHttps, null,
                ws));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http1-tls-duplex-ws-h1tls", ProbeMode.EnvoyReverseHttp1TlsToHttps, null, ws));
        return arms;
    }

    /// <summary>
    /// WebSocket echo @ H2 TLS RFC 8441 extended CONNECT → H1 plain.
    /// nginx: Not possible (no RFC 8441 extended CONNECT reverse). Peers best-effort.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildCompareWsH2Arms(bool haproxyAvailable, bool envoyAvailable)
    {
        var ws = WorkloadOptions.ForHttp2WebSocket();
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http2-duplex-ws-h2", ProbeMode.ReverseHttp2Cleartext, null, ws),
            new("yarp-reverse-http2-duplex-ws-h2", ProbeMode.YarpReverseHttp2, null, ws)
        };
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http2-duplex-ws-h2", ProbeMode.HaproxyReverseHttp2, null, ws));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http2-duplex-ws-h2", ProbeMode.EnvoyReverseHttp2, null, ws));
        return arms;
    }

    /// <summary>
    /// TWP-only true MITM 5×5 + CONNECT. Same ProbeModes/wires as reverse twins, but
    /// <see cref="ArmSpec.EnableHttpInterception"/> so noop session handlers run (lite finish OK).
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildMitmArms()
    {
        const bool intercept = true;
        return
        [
            new("twp-mitm-http1", ProbeMode.ReverseHttp1, null, EnableHttpInterception: intercept),
            new("twp-mitm-http1-to-https", ProbeMode.ReverseHttp1ToHttps, null, EnableHttpInterception: intercept),
            new("twp-mitm-http1-plain-to-h2c", ProbeMode.ReverseHttp1PlainToH2c, null, EnableHttpInterception: intercept),
            new("twp-mitm-http1-plain-to-http2", ProbeMode.ReverseHttp1PlainToHttp2, null, EnableHttpInterception: intercept),
            new("twp-mitm-http1-plain-to-http3", ProbeMode.ReverseHttp1PlainToHttp3, null, EnableHttpInterception: intercept),
            new("twp-mitm-http1-tls", ProbeMode.ReverseHttp1Tls, null, EnableHttpInterception: intercept),
            new("twp-mitm-http1-tls-to-https", ProbeMode.ReverseHttp1Mitm, null, EnableHttpInterception: intercept),
            new("twp-mitm-http1-to-h2c", ProbeMode.ReverseHttp1ToH2c, null, EnableHttpInterception: intercept),
            new("twp-mitm-http11-to-http2", ProbeMode.ReverseHttp11ToHttp2, null, EnableHttpInterception: intercept),
            new("twp-mitm-http1-to-http3", ProbeMode.ReverseHttp1ToHttp3, null, EnableHttpInterception: intercept),
            new("twp-mitm-h2c-to-h1", ProbeMode.ReverseH2cToH1, null, EnableHttpInterception: intercept),
            new("twp-mitm-h2c-to-https", ProbeMode.ReverseH2cToHttps, null, EnableHttpInterception: intercept),
            new("twp-mitm-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null, EnableHttpInterception: intercept),
            new("twp-mitm-h2c", ProbeMode.ReverseH2c, null, EnableHttpInterception: intercept),
            new("twp-mitm-h2c-to-h3", ProbeMode.ReverseH2cToH3, null, EnableHttpInterception: intercept),
            new("twp-mitm-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null, EnableHttpInterception: intercept),
            new("twp-mitm-http2-to-http1", ProbeMode.MitmHttp2ToHttp1, null, EnableHttpInterception: intercept),
            new("twp-mitm-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null, EnableHttpInterception: intercept),
            new("twp-mitm-http2", ProbeMode.ReverseHttp2, null, EnableHttpInterception: intercept),
            new("twp-mitm-http2-to-http3", ProbeMode.ReverseHttp2ToHttp3, null, EnableHttpInterception: intercept),
            new("twp-mitm-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null, EnableHttpInterception: intercept),
            new("twp-mitm-http3-to-http1", ProbeMode.MitmHttp3ToHttp1, null, EnableHttpInterception: intercept),
            new("twp-mitm-http3-to-h2c", ProbeMode.ReverseHttp3ToH2c, null, EnableHttpInterception: intercept),
            new("twp-mitm-http3-to-http2", ProbeMode.ReverseHttp3ToHttp2, null, EnableHttpInterception: intercept),
            new("twp-mitm-http3", ProbeMode.ReverseHttp3, null, EnableHttpInterception: intercept),
            new("twp-mitm-https-connect", ProbeMode.HttpsMitm, null, EnableHttpInterception: intercept)
        ];
    }

    /// <summary>
    /// Same wires as <see cref="BuildMitmArms"/> but handlers mutate headers so unchanged-lite /
    /// compressed-relay is refused (full session re-encode). Names are <c>twp-mitm-full-*</c>.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildMitmFullArms()
    {
        const bool intercept = true;
        const bool mutate = true;
        return
        [
            new("twp-mitm-full-http1", ProbeMode.ReverseHttp1, null, EnableHttpInterception: intercept,
                MutateHttpInterception: mutate),
            new("twp-mitm-full-http1-to-https", ProbeMode.ReverseHttp1ToHttps, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http1-plain-to-h2c", ProbeMode.ReverseHttp1PlainToH2c, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http1-plain-to-http2", ProbeMode.ReverseHttp1PlainToHttp2, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http1-plain-to-http3", ProbeMode.ReverseHttp1PlainToHttp3, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http1-tls", ProbeMode.ReverseHttp1Tls, null, EnableHttpInterception: intercept,
                MutateHttpInterception: mutate),
            new("twp-mitm-full-http1-tls-to-https", ProbeMode.ReverseHttp1Mitm, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http1-to-h2c", ProbeMode.ReverseHttp1ToH2c, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http11-to-http2", ProbeMode.ReverseHttp11ToHttp2, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http1-to-http3", ProbeMode.ReverseHttp1ToHttp3, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-h2c-to-h1", ProbeMode.ReverseH2cToH1, null, EnableHttpInterception: intercept,
                MutateHttpInterception: mutate),
            new("twp-mitm-full-h2c-to-https", ProbeMode.ReverseH2cToHttps, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null, EnableHttpInterception: intercept,
                MutateHttpInterception: mutate),
            new("twp-mitm-full-h2c", ProbeMode.ReverseH2c, null, EnableHttpInterception: intercept,
                MutateHttpInterception: mutate),
            new("twp-mitm-full-h2c-to-h3", ProbeMode.ReverseH2cToH3, null, EnableHttpInterception: intercept,
                MutateHttpInterception: mutate),
            new("twp-mitm-full-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http2-to-http1", ProbeMode.MitmHttp2ToHttp1, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http2", ProbeMode.ReverseHttp2, null, EnableHttpInterception: intercept,
                MutateHttpInterception: mutate),
            new("twp-mitm-full-http2-to-http3", ProbeMode.ReverseHttp2ToHttp3, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http3-to-http1", ProbeMode.MitmHttp3ToHttp1, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http3-to-h2c", ProbeMode.ReverseHttp3ToH2c, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http3-to-http2", ProbeMode.ReverseHttp3ToHttp2, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-mitm-full-http3", ProbeMode.ReverseHttp3, null, EnableHttpInterception: intercept,
                MutateHttpInterception: mutate),
            new("twp-mitm-full-https-connect", ProbeMode.HttpsMitm, null, EnableHttpInterception: intercept,
                MutateHttpInterception: mutate)
        ];
    }

    /// <summary>Local PR2 spot matrix: reverse + Full MITM pairs and YARP reverse peers.</summary>
    private static IReadOnlyList<ArmSpec> BuildSpotArms()
    {
        const bool intercept = true;
        const bool mutate = true;
        return
        [
            new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null),
            new("twp-mitm-full-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-reverse-http3-to-https-http1", ProbeMode.MitmHttp3ToHttp1, null),
            new("twp-mitm-full-http3-to-http1", ProbeMode.MitmHttp3ToHttp1, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-reverse-http3", ProbeMode.ReverseHttp3, null),
            new("twp-mitm-full-http3", ProbeMode.ReverseHttp3, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-reverse-http1", ProbeMode.ReverseHttp1, null),
            new("twp-mitm-full-http1", ProbeMode.ReverseHttp1, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-reverse-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null),
            new("twp-mitm-full-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-reverse-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null),
            new("twp-mitm-full-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null),
            new("twp-mitm-full-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("twp-reverse-http2", ProbeMode.ReverseHttp2, null),
            new("twp-mitm-full-http2", ProbeMode.ReverseHttp2, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("yarp-reverse-http3-to-https-http1", ProbeMode.YarpReverseHttp3ToHttpsHttp1, null),
            new("yarp-reverse-http3-to-http3", ProbeMode.YarpReverseHttp3ToHttp3, null)
        ];
    }

    /// <summary>
    /// Minimal arm set for <c>validate-compare-product-gates.ps1</c> (every Lite/Full/Reverse
    /// pair the script scores, plus YARP H3 reverse peers). Intended for Mac-only GHA smoke.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildProductSmokeArms(bool haproxyAvailable,
        bool envoyAvailable, bool nginxH2cAvailable)
    {
        const bool intercept = true;
        const bool mutate = true;
        var arms = new List<ArmSpec>
        {
            // H3→H1 plain
            new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null),
            new("twp-mitm-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null,
                EnableHttpInterception: intercept),
            new("twp-mitm-full-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            // H3→H1 TLS (previous Mac gate failure class)
            new("twp-reverse-http3-to-https-http1", ProbeMode.MitmHttp3ToHttp1, null),
            new("twp-mitm-http3-to-http1", ProbeMode.MitmHttp3ToHttp1, null,
                EnableHttpInterception: intercept),
            new("twp-mitm-full-http3-to-http1", ProbeMode.MitmHttp3ToHttp1, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("yarp-reverse-http3-to-https-http1", ProbeMode.YarpReverseHttp3ToHttpsHttp1, null),
            // H3→H3
            new("twp-reverse-http3", ProbeMode.ReverseHttp3, null),
            new("twp-mitm-http3", ProbeMode.ReverseHttp3, null, EnableHttpInterception: intercept),
            new("twp-mitm-full-http3", ProbeMode.ReverseHttp3, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            new("yarp-reverse-http3-to-http3", ProbeMode.YarpReverseHttp3ToHttp3, null),
            // H1 plain
            new("twp-reverse-http1", ProbeMode.ReverseHttp1, null),
            new("twp-mitm-http1", ProbeMode.ReverseHttp1, null, EnableHttpInterception: intercept),
            new("twp-mitm-full-http1", ProbeMode.ReverseHttp1, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            // H2 h2c→h2c
            new("twp-reverse-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null),
            new("twp-mitm-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null, EnableHttpInterception: intercept),
            new("twp-mitm-full-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            // H2 TLS→h2c
            new("twp-reverse-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null),
            new("twp-mitm-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null, EnableHttpInterception: intercept),
            new("twp-mitm-full-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            // H2 plain
            new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null),
            new("twp-mitm-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null,
                EnableHttpInterception: intercept),
            new("twp-mitm-full-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate),
            // H2 TLS
            new("twp-reverse-http2", ProbeMode.ReverseHttp2, null),
            new("twp-mitm-http2", ProbeMode.ReverseHttp2, null, EnableHttpInterception: intercept),
            new("twp-mitm-full-http2", ProbeMode.ReverseHttp2, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate)
        };

        // Remainder canaries (1a1d78f2) — fail Phase-1 smoke on config typos before full product.
        // Prior-knowledge h2c needs nginx 1.25.1+ (`http2 on`). A distro 1.24 binary is on PATH
        // on ubuntu-latest but cannot serve the wire; scheduling it still records
        // twp-reverse-h2c-to-h1, and the MITM gate then fails that wire as a partial pair.
        // When the canary does run, include Lite and Full so the reverse row is a complete pair.
        if (nginxH2cAvailable)
        {
            arms.Add(new("twp-reverse-h2c-to-h1", ProbeMode.ReverseH2cToH1, null));
            arms.Add(new("twp-mitm-h2c-to-h1", ProbeMode.ReverseH2cToH1, null,
                EnableHttpInterception: intercept));
            arms.Add(new("twp-mitm-full-h2c-to-h1", ProbeMode.ReverseH2cToH1, null,
                EnableHttpInterception: intercept, MutateHttpInterception: mutate));
            arms.Add(new("nginx-reverse-h2c-to-h1", ProbeMode.NginxReverseH2cToH1, null));
        }

        if (haproxyAvailable)
        {
            // twp-reverse-http2-to-h2c already in the gate set above.
            arms.Add(new("haproxy-reverse-http2-to-h2c", ProbeMode.HaproxyReverseHttp2ToH2c, null));
        }

        if (envoyAvailable)
        {
            // twp-reverse-http2 already in the gate set above (H2 TLS→H2 TLS).
            arms.Add(new("envoy-reverse-http2-to-https", ProbeMode.EnvoyReverseHttp2ToHttps, null));
        }

        return arms;
    }

    /// <summary>
    /// Library H1 baselines plus shipped CLI / Plus / Intercept edition arms.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildEditionArms() =>
    [
        new("twp-reverse-http1", ProbeMode.ReverseHttp1, null),
        new("twp-reverse-http1-tls", ProbeMode.ReverseHttp1Tls, null),
        new("twp-cli-reverse-http1", ProbeMode.TwpCliReverseHttp1, null),
        new("twp-cli-reverse-http1-tls", ProbeMode.TwpCliReverseHttp1Tls, null),
        new("twp-cli-reverse-http1-route", ProbeMode.TwpCliReverseHttp1Route, null),
        new("twp-cli-plus-base-http1", ProbeMode.TwpCliPlusBaseHttp1, null),
        new("twp-cli-plus-cache-http1", ProbeMode.TwpCliPlusCacheHttp1, null),
        new("twp-cli-intercept-http1", ProbeMode.TwpCliInterceptHttp1, null),
        new("twp-cli-plus-waf-http1", ProbeMode.TwpCliPlusWafHttp1, null),
        new("twp-cli-plus-waf-screen-http1", ProbeMode.TwpCliPlusWafScreenHttp1, null),
        new("twp-cli-plus-cidr-http1", ProbeMode.TwpCliPlusCidrHttp1, null),
        new("twp-cli-plus-jwt-http1", ProbeMode.TwpCliPlusJwtHttp1, null),
        new("twp-cli-plus-ratelimit-http1", ProbeMode.TwpCliPlusRateLimitHttp1, null),
        new("twp-cli-plus-fleet-ratelimit-http1", ProbeMode.TwpCliPlusFleetRateLimitHttp1, null),
        new("twp-cli-plus-manager-agent-http1", ProbeMode.TwpCliPlusManagerAgentHttp1, null),
        new("twp-cli-plus-resilience-http1", ProbeMode.TwpCliPlusResilienceHttp1, null),
        new("twp-cli-plus-discovery-file-http1", ProbeMode.TwpCliPlusDiscoveryFileHttp1, null,
            RewriteDiscoveryMidRamp: true),
        new("twp-cli-plus-metrics-scrape-http1", ProbeMode.TwpCliPlusMetricsScrapeHttp1, null,
            BackgroundControlPlaneScrape: true),
        new("twp-cli-plus-cache-hit-http1", ProbeMode.TwpCliPlusCacheHitHttp1, null, WarmCacheFirst: true),
        new("twp-cli-plus-cors-http1", ProbeMode.TwpCliPlusCorsHttp1, null),
        new("twp-cli-plus-circuit-http1", ProbeMode.TwpCliPlusCircuitHttp1, null),
        new("twp-cli-plus-retry-http1", ProbeMode.TwpCliPlusRetryHttp1, null),
        new("twp-cli-static-http1", ProbeMode.TwpCliStaticHttp1, null),
        new("twp-cli-logging-http1", ProbeMode.TwpCliLoggingHttp1, null),
        new("twp-cli-lb-leasttime-http1", ProbeMode.TwpCliLbLeastTimeHttp1, null),
        new("twp-cli-dialect-twp-http1", ProbeMode.TwpCliDialectTwpHttp1, null),
        new("twp-cli-policies-http1", ProbeMode.TwpCliPoliciesHttp1, null),
        new("twp-cli-mirror-http1", ProbeMode.TwpCliMirrorHttp1, null),
        new("twp-cli-cluster-client-http1", ProbeMode.TwpCliClusterClientHttp1, null),
        new("twp-cli-retry-http1", ProbeMode.TwpCliRetryHttp1, null),
        new("twp-cli-conncap-http1", ProbeMode.TwpCliConnCapHttp1, null),
        new("twp-cli-extauth-http1", ProbeMode.TwpCliExtAuthHttp1, null),
        new("twp-cli-script-lua-noop-http1", ProbeMode.TwpCliScriptLuaNoopHttp1, null),
        new("twp-cli-script-lua-header-http1", ProbeMode.TwpCliScriptLuaHeaderHttp1, null),
        new("twp-cli-script-wasm-noop-http1", ProbeMode.TwpCliScriptWasmNoopHttp1, null),
        new("twp-cli-slow-upstream-http1", ProbeMode.TwpCliSlowUpstreamHttp1, null),
        new("twp-cli-script-lua-slow-upstream-http1", ProbeMode.TwpCliScriptLuaSlowUpstreamHttp1, null),
        new("twp-cli-script-1in50-http1", ProbeMode.TwpCliScript1In50Http1, null),
        new("twp-cli-plugin-dotnet-noop-http1", ProbeMode.TwpCliPluginDotNetNoopHttp1, null),
        new("twp-cli-geo-http1", ProbeMode.TwpCliGeoHttp1, null),
        new("twp-cli-compress-h2-h2", ProbeMode.TwpCliCompressH2H2, null),
        new("twp-cli-compress-h3", ProbeMode.TwpCliCompressH3, null),
        new("twp-cli-health-grpc-http1", ProbeMode.TwpCliHealthGrpcHttp1, null),
        new("twp-cli-zoneaware-http1", ProbeMode.TwpCliZoneAwareHttp1, null),
        new("twp-cli-tcp-tlsterm", ProbeMode.TwpCliTcpTlsTerm, null),
        new("twp-ws-h3", ProbeMode.TwpWsH3, null),
        new("twp-cli-compress-zstd-http1", ProbeMode.TwpCliCompressZstdHttp1, null),
        new("twp-cli-overload-http1", ProbeMode.TwpCliOverloadHttp1, null),
        new("twp-cli-hotrestart-http1", ProbeMode.TwpCliHotRestartHttp1, null),
        // Phase C3 real-world edition rows: mTLS, JWT plus rate limit on one route, JSON access log.
        new("twp-cli-mtls-http1", ProbeMode.TwpCliMutualTlsHttp1, null, WorkloadOptions.ForMutualTls()),
        new("twp-cli-jwt-ratelimit-http1", ProbeMode.TwpCliPlusJwtRateLimitHttp1, null),
        new("twp-cli-accesslog-json-http1", ProbeMode.TwpCliAccessLogJson, null)
    ];

    private static IReadOnlyList<ArmSpec> BuildFullMatrixArms(bool nginxAvailable, bool nginxHttp3Available,
        bool haproxyAvailable, bool haproxyHttp3Available, bool envoyAvailable, bool envoyHttp3Available)
    {
        // Full 5×5 Client×Origin reverse cartesian: TWP + YARP for each cell; native peers after YARP.
        var arms = new List<ArmSpec>
        {
            // H1 plain client
            new("twp-reverse-http1", ProbeMode.ReverseHttp1, null),
            new("yarp-reverse-http1", ProbeMode.YarpReverseHttp1, null),
            new("twp-reverse-http1-to-https", ProbeMode.ReverseHttp1ToHttps, null),
            new("yarp-reverse-http1-to-https", ProbeMode.YarpReverseHttp1ToHttps, null),
            new("twp-reverse-http1-plain-to-h2c", ProbeMode.ReverseHttp1PlainToH2c, null),
            new("yarp-reverse-http1-plain-to-h2c", ProbeMode.YarpReverseHttp1PlainToH2c, null),
            new("twp-reverse-http1-plain-to-http2", ProbeMode.ReverseHttp1PlainToHttp2, null),
            new("yarp-reverse-http1-plain-to-http2", ProbeMode.YarpReverseHttp1PlainToHttp2, null),
            new("twp-reverse-http1-plain-to-http3", ProbeMode.ReverseHttp1PlainToHttp3, null),
            new("yarp-reverse-http1-plain-to-http3", ProbeMode.YarpReverseHttp1PlainToHttp3, null),
            // H1 TLS client
            new("twp-reverse-http1-tls", ProbeMode.ReverseHttp1Tls, null),
            new("yarp-reverse-http1-tls", ProbeMode.YarpReverseHttp1Tls, null),
            new("twp-reverse-http1-mitm", ProbeMode.ReverseHttp1Mitm, null),
            new("yarp-reverse-http1-tls-to-https", ProbeMode.YarpReverseHttp1TlsToHttps, null),
            new("twp-reverse-http1-to-h2c", ProbeMode.ReverseHttp1ToH2c, null),
            new("yarp-reverse-http1-to-h2c", ProbeMode.YarpReverseHttp1ToH2c, null),
            new("twp-reverse-http11-to-http2", ProbeMode.ReverseHttp11ToHttp2, null),
            new("yarp-reverse-http11-to-http2", ProbeMode.YarpReverseHttp11ToHttp2, null),
            new("twp-reverse-http1-to-http3", ProbeMode.ReverseHttp1ToHttp3, null),
            new("yarp-reverse-http1-to-http3", ProbeMode.YarpReverseHttp1ToHttp3, null),
            // H2 plain (h2c) client
            new("twp-reverse-h2c-to-h1", ProbeMode.ReverseH2cToH1, null),
            new("yarp-reverse-h2c-to-h1", ProbeMode.YarpReverseH2cToH1, null),
            new("twp-reverse-h2c-to-https", ProbeMode.ReverseH2cToHttps, null),
            new("yarp-reverse-h2c-to-https", ProbeMode.YarpReverseH2cToHttps, null),
            new("twp-reverse-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null),
            new("yarp-reverse-h2c-to-h2c", ProbeMode.YarpReverseH2cToH2c, null),
            new("twp-reverse-h2c", ProbeMode.ReverseH2c, null),
            new("yarp-reverse-h2c", ProbeMode.YarpReverseH2c, null),
            new("twp-reverse-h2c-to-h3", ProbeMode.ReverseH2cToH3, null),
            new("yarp-reverse-h2c-to-h3", ProbeMode.YarpReverseH2cToH3, null),
            // H2 TLS client
            new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null),
            new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null),
            new("twp-reverse-http2-to-https-http1", ProbeMode.MitmHttp2ToHttp1, null),
            new("yarp-reverse-http2-to-https-http1", ProbeMode.YarpReverseHttp2ToHttpsHttp1, null),
            new("twp-reverse-http2-to-h2c", ProbeMode.ReverseHttp2ToH2c, null),
            new("yarp-reverse-http2-to-h2c", ProbeMode.YarpReverseHttp2ToH2c, null),
            new("twp-reverse-http2", ProbeMode.ReverseHttp2, null),
            new("yarp-reverse-http2-to-https", ProbeMode.YarpReverseHttp2ToHttps, null),
            new("twp-reverse-http2-to-http3", ProbeMode.ReverseHttp2ToHttp3, null),
            new("yarp-reverse-http2-to-http3", ProbeMode.YarpReverseHttp2ToHttp3, null),
            // H3 QUIC client
            new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null),
            new("yarp-reverse-http3-cleartext", ProbeMode.YarpReverseHttp3Cleartext, null),
            new("twp-reverse-http3-to-https-http1", ProbeMode.MitmHttp3ToHttp1, null),
            new("yarp-reverse-http3-to-https-http1", ProbeMode.YarpReverseHttp3ToHttpsHttp1, null),
            new("twp-reverse-http3-to-h2c", ProbeMode.ReverseHttp3ToH2c, null),
            new("yarp-reverse-http3-to-h2c", ProbeMode.YarpReverseHttp3ToH2c, null),
            new("twp-reverse-http3-to-http2", ProbeMode.ReverseHttp3ToHttp2, null),
            new("yarp-reverse-http3-to-http2", ProbeMode.YarpReverseHttp3ToHttp2, null),
            new("twp-reverse-http3", ProbeMode.ReverseHttp3, null),
            new("yarp-reverse-http3-to-http3", ProbeMode.YarpReverseHttp3ToHttp3, null)
        };

        // Native terminate peers: H1/H2/H3 inbound → H1 origin, plus product-possible remainder (PeerWire).
        InsertTerminatePeersAfterYarp(arms, ProbeMode.YarpReverseHttp1, nginxAvailable,
            "nginx-reverse-http1", ProbeMode.NginxReverseHttp1, haproxyAvailable,
            "haproxy-reverse-http1", ProbeMode.HaproxyReverseHttp1, envoyAvailable,
            "envoy-reverse-http1", ProbeMode.EnvoyReverseHttp1);
        InsertTerminatePeersAfterYarp(arms, ProbeMode.YarpReverseHttp1ToHttps, nginxAvailable,
            "nginx-reverse-http1-to-https", ProbeMode.NginxReverseHttp1ToHttps, haproxyAvailable,
            "haproxy-reverse-http1-to-https", ProbeMode.HaproxyReverseHttp1ToHttps, envoyAvailable,
            "envoy-reverse-http1-to-https", ProbeMode.EnvoyReverseHttp1ToHttps);
        InsertTerminatePeersAfterYarp(arms, ProbeMode.YarpReverseHttp1Tls, nginxAvailable,
            "nginx-reverse-http1-tls", ProbeMode.NginxReverseHttp1Tls, haproxyAvailable,
            "haproxy-reverse-http1-tls", ProbeMode.HaproxyReverseHttp1Tls, envoyAvailable,
            "envoy-reverse-http1-tls", ProbeMode.EnvoyReverseHttp1Tls);
        InsertTerminatePeersAfterYarp(arms, ProbeMode.YarpReverseHttp1TlsToHttps, nginxAvailable,
            "nginx-reverse-http1-tls-to-https", ProbeMode.NginxReverseHttp1TlsToHttps, haproxyAvailable,
            "haproxy-reverse-http1-tls-to-https", ProbeMode.HaproxyReverseHttp1TlsToHttps, envoyAvailable,
            "envoy-reverse-http1-tls-to-https", ProbeMode.EnvoyReverseHttp1TlsToHttps);
        InsertTerminatePeersAfterYarp(arms, ProbeMode.YarpReverseHttp2, nginxAvailable,
            "nginx-reverse-http2", ProbeMode.NginxReverseHttp2, haproxyAvailable,
            "haproxy-reverse-http2", ProbeMode.HaproxyReverseHttp2, envoyAvailable,
            "envoy-reverse-http2", ProbeMode.EnvoyReverseHttp2);
        InsertTerminatePeersAfterYarp(arms, ProbeMode.YarpReverseHttp2ToHttpsHttp1, nginxAvailable,
            "nginx-reverse-http2-to-https-http1", ProbeMode.NginxReverseHttp2ToHttpsHttp1, haproxyAvailable,
            "haproxy-reverse-http2-to-https-http1", ProbeMode.HaproxyReverseHttp2ToHttpsHttp1, envoyAvailable,
            "envoy-reverse-http2-to-https-http1", ProbeMode.EnvoyReverseHttp2ToHttpsHttp1);
        if (nginxHttp3Available || haproxyHttp3Available || envoyHttp3Available)
        {
            var i = arms.FindIndex(a => a.Mode == ProbeMode.YarpReverseHttp3Cleartext);
            if (i >= 0)
            {
                var insertAt = i + 1;
                if (haproxyHttp3Available)
                    arms.Insert(insertAt++,
                        new("haproxy-reverse-http3-cleartext", ProbeMode.HaproxyReverseHttp3Cleartext, null));
                if (envoyHttp3Available)
                    arms.Insert(insertAt++,
                        new("envoy-reverse-http3-cleartext", ProbeMode.EnvoyReverseHttp3Cleartext, null));
                if (nginxHttp3Available)
                    arms.Insert(insertAt,
                        new("nginx-reverse-http3-cleartext", ProbeMode.NginxReverseHttp3Cleartext, null));
            }

            i = arms.FindIndex(a => a.Mode == ProbeMode.YarpReverseHttp3ToHttpsHttp1);
            if (i >= 0)
            {
                var insertAt = i + 1;
                if (haproxyHttp3Available)
                    arms.Insert(insertAt++,
                        new("haproxy-reverse-http3-to-https-http1", ProbeMode.HaproxyReverseHttp3ToHttpsHttp1, null));
                if (envoyHttp3Available)
                    arms.Insert(insertAt++,
                        new("envoy-reverse-http3-to-https-http1", ProbeMode.EnvoyReverseHttp3ToHttpsHttp1, null));
                if (nginxHttp3Available)
                    arms.Insert(insertAt,
                        new("nginx-reverse-http3-to-https-http1", ProbeMode.NginxReverseHttp3ToHttpsHttp1, null));
            }
        }

        // Native remainder: product-possible h2c inbound and H2/H3 origin (see PeerWire).
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp1PlainToH2c, nginxAvailable: false,
            haproxyAvailable, envoyAvailable, null,
            "haproxy-reverse-http1-plain-to-h2c", "envoy-reverse-http1-plain-to-h2c");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp1PlainToHttp2, nginxAvailable: false,
            haproxyAvailable, envoyAvailable, null,
            "haproxy-reverse-http1-plain-to-http2", "envoy-reverse-http1-plain-to-http2");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp1PlainToHttp3, nginxAvailable: false,
            haproxyAvailable: false, envoyHttp3Available, null,
            null, "envoy-reverse-http1-plain-to-http3");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp1ToH2c, nginxAvailable: false,
            haproxyAvailable, envoyAvailable, null,
            "haproxy-reverse-http1-to-h2c", "envoy-reverse-http1-to-h2c");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp11ToHttp2, nginxAvailable: false,
            haproxyAvailable, envoyAvailable, null,
            "haproxy-reverse-http11-to-http2", "envoy-reverse-http11-to-http2");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp1ToHttp3, nginxAvailable: false,
            haproxyAvailable: false, envoyHttp3Available, null,
            null, "envoy-reverse-http1-to-http3");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseH2cToH1, nginxAvailable,
            haproxyAvailable, envoyAvailable,
            "nginx-reverse-h2c-to-h1", "haproxy-reverse-h2c-to-h1", "envoy-reverse-h2c-to-h1");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseH2cToHttps, nginxAvailable,
            haproxyAvailable, envoyAvailable,
            "nginx-reverse-h2c-to-https", "haproxy-reverse-h2c-to-https", "envoy-reverse-h2c-to-https");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseH2cToH2c, nginxAvailable: false,
            haproxyAvailable, envoyAvailable, null,
            "haproxy-reverse-h2c-to-h2c", "envoy-reverse-h2c-to-h2c");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseH2c, nginxAvailable: false,
            haproxyAvailable, envoyAvailable, null,
            "haproxy-reverse-h2c", "envoy-reverse-h2c");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseH2cToH3, nginxAvailable: false,
            haproxyAvailable: false, envoyHttp3Available, null,
            null, "envoy-reverse-h2c-to-h3");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp2ToH2c, nginxAvailable: false,
            haproxyAvailable, envoyAvailable, null,
            "haproxy-reverse-http2-to-h2c", "envoy-reverse-http2-to-h2c");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp2ToHttps, nginxAvailable: false,
            haproxyAvailable, envoyAvailable, null,
            "haproxy-reverse-http2-to-https", "envoy-reverse-http2-to-https");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp2ToHttp3, nginxAvailable: false,
            haproxyAvailable: false, envoyHttp3Available, null,
            null, "envoy-reverse-http2-to-http3");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp3ToH2c, nginxAvailable: false,
            haproxyHttp3Available, envoyHttp3Available, null,
            "haproxy-reverse-http3-to-h2c", "envoy-reverse-http3-to-h2c");
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp3ToHttp2, nginxAvailable: false,
            haproxyHttp3Available, envoyHttp3Available, null,
            "haproxy-reverse-http3-to-http2", "envoy-reverse-http3-to-http2");
        // HAProxy has no QUIC backend — H3↔H3 is Envoy-only among terminate peers.
        InsertNativeRemainderAfterYarp(arms, ProbeMode.YarpReverseHttp3ToHttp3, nginxAvailable: false,
            haproxyAvailable: false, envoyHttp3Available, null,
            null, "envoy-reverse-http3-to-http3");
        if (PingoraHost.ResolvePingoraExecutable() != null)
        {
            foreach (var wire in PeerWire.All)
            {
                if (wire.Product == PeerProduct.Pingora && !PeerWire.NeedsQuicBuild(wire))
                    arms.Add(new(wire.Name, wire.Mode, null));
            }
        }

        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildNginxHttpsArms(bool nginxAvailable, bool nginxHttp3Available)
    {
        // Peer TWP+YARP on the same wires so local/GHA smoke can confirm ÷nginx ratios.
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1-to-https", ProbeMode.ReverseHttp1ToHttps, null),
            new("yarp-reverse-http1-to-https", ProbeMode.YarpReverseHttp1ToHttps, null)
        };
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http1-to-https", ProbeMode.NginxReverseHttp1ToHttps, null));

        arms.Add(new("twp-reverse-http1-mitm", ProbeMode.ReverseHttp1Mitm, null));
        arms.Add(new("yarp-reverse-http1-tls-to-https", ProbeMode.YarpReverseHttp1TlsToHttps, null));
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http1-tls-to-https", ProbeMode.NginxReverseHttp1TlsToHttps, null));

        arms.Add(new("twp-reverse-http2-to-https-http1", ProbeMode.MitmHttp2ToHttp1, null));
        arms.Add(new("yarp-reverse-http2-to-https-http1", ProbeMode.YarpReverseHttp2ToHttpsHttp1, null));
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http2-to-https-http1", ProbeMode.NginxReverseHttp2ToHttpsHttp1, null));

        arms.Add(new("twp-reverse-http3-to-https-http1", ProbeMode.MitmHttp3ToHttp1, null));
        arms.Add(new("yarp-reverse-http3-to-https-http1", ProbeMode.YarpReverseHttp3ToHttpsHttp1, null));
        if (nginxHttp3Available)
            arms.Add(new("nginx-reverse-http3-to-https-http1", ProbeMode.NginxReverseHttp3ToHttpsHttp1, null));

        arms.Add(new("twp-reverse-h2c-to-h1", ProbeMode.ReverseH2cToH1, null));
        arms.Add(new("yarp-reverse-h2c-to-h1", ProbeMode.YarpReverseH2cToH1, null));
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-h2c-to-h1", ProbeMode.NginxReverseH2cToH1, null));
        arms.Add(new("twp-reverse-h2c-to-https", ProbeMode.ReverseH2cToHttps, null));
        arms.Add(new("yarp-reverse-h2c-to-https", ProbeMode.YarpReverseH2cToHttps, null));
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-h2c-to-https", ProbeMode.NginxReverseH2cToHttps, null));

        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildHaproxySmokeArms(bool haproxyAvailable, bool haproxyHttp3Available)
    {
        if (!haproxyAvailable)
            return [];
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1", ProbeMode.ReverseHttp1, null),
            new("haproxy-reverse-http1", ProbeMode.HaproxyReverseHttp1, null),
            new("yarp-reverse-http1", ProbeMode.YarpReverseHttp1, null),
            new("twp-reverse-http1-tls", ProbeMode.ReverseHttp1Tls, null),
            new("haproxy-reverse-http1-tls", ProbeMode.HaproxyReverseHttp1Tls, null),
            new("yarp-reverse-http1-tls", ProbeMode.YarpReverseHttp1Tls, null),
            new("twp-reverse-http1-to-https", ProbeMode.ReverseHttp1ToHttps, null),
            new("haproxy-reverse-http1-to-https", ProbeMode.HaproxyReverseHttp1ToHttps, null),
            new("yarp-reverse-http1-to-https", ProbeMode.YarpReverseHttp1ToHttps, null),
            new("twp-reverse-http1-mitm", ProbeMode.ReverseHttp1Mitm, null),
            new("haproxy-reverse-http1-tls-to-https", ProbeMode.HaproxyReverseHttp1TlsToHttps, null),
            new("yarp-reverse-http1-tls-to-https", ProbeMode.YarpReverseHttp1TlsToHttps, null),
            new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null),
            new("haproxy-reverse-http2", ProbeMode.HaproxyReverseHttp2, null),
            new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null),
            new("twp-reverse-http2-to-https-http1", ProbeMode.MitmHttp2ToHttp1, null),
            new("haproxy-reverse-http2-to-https-http1", ProbeMode.HaproxyReverseHttp2ToHttpsHttp1, null),
            new("yarp-reverse-http2-to-https-http1", ProbeMode.YarpReverseHttp2ToHttpsHttp1, null)
        };
        if (haproxyHttp3Available)
        {
            arms.Add(new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null));
            arms.Add(new("haproxy-reverse-http3-cleartext", ProbeMode.HaproxyReverseHttp3Cleartext, null));
            arms.Add(new("yarp-reverse-http3-cleartext", ProbeMode.YarpReverseHttp3Cleartext, null));
            arms.Add(new("twp-reverse-http3-to-https-http1", ProbeMode.MitmHttp3ToHttp1, null));
            arms.Add(new("haproxy-reverse-http3-to-https-http1", ProbeMode.HaproxyReverseHttp3ToHttpsHttp1, null));
            arms.Add(new("yarp-reverse-http3-to-https-http1", ProbeMode.YarpReverseHttp3ToHttpsHttp1, null));
        }

        foreach (var wire in PeerWire.All)
        {
            if (wire.Product != PeerProduct.Haproxy)
                continue;
            if (!NativeWireAvailable(wire, nginxAvailable: false, haproxyAvailable: true, haproxyHttp3Available,
                    envoyAvailable: false, envoyHttp3Available: false))
                continue;
            arms.Add(new(wire.Name, wire.Mode, null));
        }

        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildEnvoySmokeArms(bool envoyAvailable, bool envoyHttp3Available)
    {
        if (!envoyAvailable)
            return [];
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1", ProbeMode.ReverseHttp1, null),
            new("envoy-reverse-http1", ProbeMode.EnvoyReverseHttp1, null),
            new("yarp-reverse-http1", ProbeMode.YarpReverseHttp1, null),
            new("twp-reverse-http1-tls", ProbeMode.ReverseHttp1Tls, null),
            new("envoy-reverse-http1-tls", ProbeMode.EnvoyReverseHttp1Tls, null),
            new("yarp-reverse-http1-tls", ProbeMode.YarpReverseHttp1Tls, null),
            new("twp-reverse-http1-to-https", ProbeMode.ReverseHttp1ToHttps, null),
            new("envoy-reverse-http1-to-https", ProbeMode.EnvoyReverseHttp1ToHttps, null),
            new("yarp-reverse-http1-to-https", ProbeMode.YarpReverseHttp1ToHttps, null),
            new("twp-reverse-http1-mitm", ProbeMode.ReverseHttp1Mitm, null),
            new("envoy-reverse-http1-tls-to-https", ProbeMode.EnvoyReverseHttp1TlsToHttps, null),
            new("yarp-reverse-http1-tls-to-https", ProbeMode.YarpReverseHttp1TlsToHttps, null),
            new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null),
            new("envoy-reverse-http2", ProbeMode.EnvoyReverseHttp2, null),
            new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null),
            new("twp-reverse-http2-to-https-http1", ProbeMode.MitmHttp2ToHttp1, null),
            new("envoy-reverse-http2-to-https-http1", ProbeMode.EnvoyReverseHttp2ToHttpsHttp1, null),
            new("yarp-reverse-http2-to-https-http1", ProbeMode.YarpReverseHttp2ToHttpsHttp1, null)
        };
        if (envoyHttp3Available)
        {
            arms.Add(new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null));
            arms.Add(new("envoy-reverse-http3-cleartext", ProbeMode.EnvoyReverseHttp3Cleartext, null));
            arms.Add(new("yarp-reverse-http3-cleartext", ProbeMode.YarpReverseHttp3Cleartext, null));
            arms.Add(new("twp-reverse-http3-to-https-http1", ProbeMode.MitmHttp3ToHttp1, null));
            arms.Add(new("envoy-reverse-http3-to-https-http1", ProbeMode.EnvoyReverseHttp3ToHttpsHttp1, null));
            arms.Add(new("yarp-reverse-http3-to-https-http1", ProbeMode.YarpReverseHttp3ToHttpsHttp1, null));
        }

        foreach (var wire in PeerWire.All)
        {
            if (wire.Product != PeerProduct.Envoy)
                continue;
            if (!NativeWireAvailable(wire, nginxAvailable: false, haproxyAvailable: false, haproxyQuicAvailable: false,
                    envoyAvailable: true, envoyHttp3Available))
                continue;
            arms.Add(new(wire.Name, wire.Mode, null));
        }

        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildPingoraSmokeArms()
    {
        if (PingoraHost.ResolvePingoraExecutable() == null)
            return [];
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1", ProbeMode.ReverseHttp1, null),
            new("pingora-reverse-http1", ProbeMode.PingoraReverseHttp1, null),
            new("yarp-reverse-http1", ProbeMode.YarpReverseHttp1, null),
            new("twp-reverse-http1-tls", ProbeMode.ReverseHttp1Tls, null),
            new("pingora-reverse-http1-tls", ProbeMode.PingoraReverseHttp1Tls, null),
            new("yarp-reverse-http1-tls", ProbeMode.YarpReverseHttp1Tls, null),
            new("twp-reverse-http1-to-https", ProbeMode.ReverseHttp1ToHttps, null),
            new("pingora-reverse-http1-to-https", ProbeMode.PingoraReverseHttp1ToHttps, null),
            new("yarp-reverse-http1-to-https", ProbeMode.YarpReverseHttp1ToHttps, null),
            new("twp-reverse-http1-mitm", ProbeMode.ReverseHttp1Mitm, null),
            new("pingora-reverse-http1-tls-to-https", ProbeMode.PingoraReverseHttp1TlsToHttps, null),
            new("yarp-reverse-http1-tls-to-https", ProbeMode.YarpReverseHttp1TlsToHttps, null),
            new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null),
            new("pingora-reverse-http2", ProbeMode.PingoraReverseHttp2, null),
            new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null),
            new("twp-reverse-http2-to-https-http1", ProbeMode.MitmHttp2ToHttp1, null),
            new("pingora-reverse-http2-to-https-http1", ProbeMode.PingoraReverseHttp2ToHttpsHttp1, null),
            new("yarp-reverse-http2-to-https-http1", ProbeMode.YarpReverseHttp2ToHttpsHttp1, null)
        };
        var existingNames = new HashSet<string>(arms.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var wire in PeerWire.All)
        {
            if (wire.Product != PeerProduct.Pingora || PeerWire.NeedsQuicBuild(wire))
                continue;
            if (!NativeWireAvailable(wire, nginxAvailable: false, haproxyAvailable: false, haproxyQuicAvailable: false,
                    envoyAvailable: false, envoyHttp3Available: false))
                continue;
            if (!existingNames.Add(wire.Name))
                continue;
            arms.Add(new(wire.Name, wire.Mode, null));
        }

        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildCompareArms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable)
    {
        var arms = new List<ArmSpec>();
        AppendComparePeers(arms, "reverse-http1", ProbeMode.ReverseHttp1, ProbeMode.YarpReverseHttp1,
            ProbeMode.NginxReverseHttp1, ProbeMode.HaproxyReverseHttp1, ProbeMode.EnvoyReverseHttp1,
            nginxAvailable, haproxyAvailable, envoyAvailable);
        arms.Add(new("twp-https-mitm", ProbeMode.HttpsMitm, null));
        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildCompareHttp2Arms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable)
    {
        var arms = new List<ArmSpec>();
        AppendComparePeers(arms, "reverse-http2", ProbeMode.ReverseHttp2, ProbeMode.YarpReverseHttp2,
            ProbeMode.NginxReverseHttp2, ProbeMode.HaproxyReverseHttp2, ProbeMode.EnvoyReverseHttp2,
            nginxAvailable, haproxyAvailable, envoyAvailable);
        arms.Add(new("twp-reverse-http3", ProbeMode.ReverseHttp3, null));
        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildCompareTlsArms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable)
    {
        var arms = new List<ArmSpec>();
        AppendComparePeers(arms, "reverse-http1-tls", ProbeMode.ReverseHttp1Tls, ProbeMode.YarpReverseHttp1Tls,
            ProbeMode.NginxReverseHttp1Tls, ProbeMode.HaproxyReverseHttp1Tls, ProbeMode.EnvoyReverseHttp1Tls,
            nginxAvailable, haproxyAvailable, envoyAvailable);
        AppendComparePeers(arms, "reverse-http2", ProbeMode.ReverseHttp2, ProbeMode.YarpReverseHttp2,
            ProbeMode.NginxReverseHttp2, ProbeMode.HaproxyReverseHttp2, ProbeMode.EnvoyReverseHttp2,
            nginxAvailable, haproxyAvailable, envoyAvailable);
        arms.Add(new("twp-reverse-http3", ProbeMode.ReverseHttp3, null));
        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildCompareTerminateArms(bool nginxAvailable, bool nginxHttp3Available,
        bool haproxyAvailable, bool haproxyHttp3Available, bool envoyAvailable, bool envoyHttp3Available)
    {
        var arms = new List<ArmSpec>();
        AppendComparePeers(arms, "reverse-http1-tls", ProbeMode.ReverseHttp1Tls, ProbeMode.YarpReverseHttp1Tls,
            ProbeMode.NginxReverseHttp1Tls, ProbeMode.HaproxyReverseHttp1Tls, ProbeMode.EnvoyReverseHttp1Tls,
            nginxAvailable, haproxyAvailable, envoyAvailable);
        arms.Add(new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null));
        arms.Add(new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null));
        arms.Add(new("twp-reverse-h2c-to-h1", ProbeMode.ReverseH2cToH1, null));
        arms.Add(new("yarp-reverse-h2c-to-h1", ProbeMode.YarpReverseH2cToH1, null));
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http2", ProbeMode.NginxReverseHttp2, null));
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http2", ProbeMode.HaproxyReverseHttp2, null));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http2", ProbeMode.EnvoyReverseHttp2, null));
        arms.Add(new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null));
        if (nginxHttp3Available)
            arms.Add(new("nginx-reverse-http3-cleartext", ProbeMode.NginxReverseHttp3Cleartext, null));
        if (haproxyHttp3Available)
            arms.Add(new("haproxy-reverse-http3-cleartext", ProbeMode.HaproxyReverseHttp3Cleartext, null));
        if (envoyHttp3Available)
            arms.Add(new("envoy-reverse-http3-cleartext", ProbeMode.EnvoyReverseHttp3Cleartext, null));
        arms.Add(new("yarp-reverse-http3-cleartext", ProbeMode.YarpReverseHttp3Cleartext, null));
        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildCompareSameArms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable)
    {
        var arms = new List<ArmSpec>();
        AppendComparePeers(arms, "reverse-http1", ProbeMode.ReverseHttp1, ProbeMode.YarpReverseHttp1,
            ProbeMode.NginxReverseHttp1, ProbeMode.HaproxyReverseHttp1, ProbeMode.EnvoyReverseHttp1,
            nginxAvailable, haproxyAvailable, envoyAvailable);
        AppendComparePeers(arms, "reverse-http1-tls", ProbeMode.ReverseHttp1Tls, ProbeMode.YarpReverseHttp1Tls,
            ProbeMode.NginxReverseHttp1Tls, ProbeMode.HaproxyReverseHttp1Tls, ProbeMode.EnvoyReverseHttp1Tls,
            nginxAvailable, haproxyAvailable, envoyAvailable);
        arms.Add(new("twp-reverse-http1-to-https", ProbeMode.ReverseHttp1ToHttps, null));
        arms.Add(new("yarp-reverse-http1-to-https", ProbeMode.YarpReverseHttp1ToHttps, null));
        arms.Add(new("twp-https-mitm", ProbeMode.HttpsMitm, null));
        arms.Add(new("twp-reverse-http2", ProbeMode.ReverseHttp2, null));
        arms.Add(new("twp-reverse-h2c-to-h2c", ProbeMode.ReverseH2cToH2c, null));
        arms.Add(new("yarp-reverse-h2c-to-h2c", ProbeMode.YarpReverseH2cToH2c, null));
        arms.Add(new("twp-reverse-h2c", ProbeMode.ReverseH2c, null));
        arms.Add(new("yarp-reverse-h2c", ProbeMode.YarpReverseH2c, null));
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http2", ProbeMode.NginxReverseHttp2, null));
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http2", ProbeMode.HaproxyReverseHttp2, null));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http2", ProbeMode.EnvoyReverseHttp2, null));
        arms.Add(new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null));
        arms.Add(new("twp-reverse-http3", ProbeMode.ReverseHttp3, null));
        arms.Add(new("yarp-reverse-http3-to-http3", ProbeMode.YarpReverseHttp3ToHttp3, null));
        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildCompareHttp3CleartextArms(bool nginxAvailable,
        bool nginxHttp3Available, bool haproxyAvailable, bool haproxyHttp3Available, bool envoyAvailable,
        bool envoyHttp3Available)
    {
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null),
            new("yarp-reverse-http3-cleartext", ProbeMode.YarpReverseHttp3Cleartext, null)
        };
        if (nginxHttp3Available)
            arms.Add(new("nginx-reverse-http3-cleartext", ProbeMode.NginxReverseHttp3Cleartext, null));
        if (haproxyHttp3Available)
            arms.Add(new("haproxy-reverse-http3-cleartext", ProbeMode.HaproxyReverseHttp3Cleartext, null));
        if (envoyHttp3Available)
            arms.Add(new("envoy-reverse-http3-cleartext", ProbeMode.EnvoyReverseHttp3Cleartext, null));
        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildCompareCeilingArms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable)
    {
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1", ProbeMode.ReverseHttp1, null),
            new("bare-reverse-http1", ProbeMode.BareReverseHttp1, null),
            new("yarp-reverse-http1", ProbeMode.YarpReverseHttp1, null),
            new("twp-reverse-http1-tls", ProbeMode.ReverseHttp1Tls, null),
            new("bare-reverse-http1-tls", ProbeMode.BareReverseHttp1Tls, null),
            new("yarp-reverse-http1-tls", ProbeMode.YarpReverseHttp1Tls, null),
            new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null),
            new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null)
        };
        if (nginxAvailable)
        {
            arms.Insert(2, new("nginx-reverse-http1", ProbeMode.NginxReverseHttp1, null));
            arms.Insert(6, new("nginx-reverse-http1-tls", ProbeMode.NginxReverseHttp1Tls, null));
            arms.Insert(10, new("nginx-reverse-http2", ProbeMode.NginxReverseHttp2, null));
        }

        if (haproxyAvailable)
        {
            var i = arms.FindIndex(a => a.Mode == ProbeMode.YarpReverseHttp1);
            if (i >= 0)
                arms.Insert(i + 1, new("haproxy-reverse-http1", ProbeMode.HaproxyReverseHttp1, null));
            i = arms.FindIndex(a => a.Mode == ProbeMode.YarpReverseHttp1Tls);
            if (i >= 0)
                arms.Insert(i + 1, new("haproxy-reverse-http1-tls", ProbeMode.HaproxyReverseHttp1Tls, null));
            i = arms.FindIndex(a => a.Mode == ProbeMode.YarpReverseHttp2);
            if (i >= 0)
                arms.Insert(i + 1, new("haproxy-reverse-http2", ProbeMode.HaproxyReverseHttp2, null));
        }

        if (envoyAvailable)
        {
            var i = arms.FindIndex(a => a.Mode == ProbeMode.YarpReverseHttp1);
            if (i >= 0)
                arms.Insert(i + 1, new("envoy-reverse-http1", ProbeMode.EnvoyReverseHttp1, null));
            i = arms.FindIndex(a => a.Mode == ProbeMode.YarpReverseHttp1Tls);
            if (i >= 0)
                arms.Insert(i + 1, new("envoy-reverse-http1-tls", ProbeMode.EnvoyReverseHttp1Tls, null));
            i = arms.FindIndex(a => a.Mode == ProbeMode.YarpReverseHttp2);
            if (i >= 0)
                arms.Insert(i + 1, new("envoy-reverse-http2", ProbeMode.EnvoyReverseHttp2, null));
        }

        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildSaturationArms(bool nginxAvailable, bool bombardierAvailable,
        bool nginxHttp3Available, bool haproxyAvailable, bool haproxyHttp3Available, bool envoyAvailable,
        bool envoyHttp3Available)
    {
        // Block A — H1 plain
        var arms = new List<ArmSpec>
        {
            new("origin-direct", ProbeMode.OriginDirect, null)
        };
        if (bombardierAvailable)
        {
            arms.Add(new("origin-direct-bombardier", ProbeMode.OriginDirect, null,
                PreferredGenerator: BombardierLoadGenerator.GeneratorName));
        }

        arms.Add(new("bare-reverse-http1", ProbeMode.BareReverseHttp1, null));
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http1", ProbeMode.NginxReverseHttp1, null));
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http1", ProbeMode.HaproxyReverseHttp1, null));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http1", ProbeMode.EnvoyReverseHttp1, null));
        arms.Add(new("yarp-reverse-http1", ProbeMode.YarpReverseHttp1, null));
        arms.Add(new("twp-reverse-http1", ProbeMode.ReverseHttp1, null));

        // Block B — H2 TLS → H1 cleartext (peer ratios, not % of H1 origin-direct)
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http2", ProbeMode.NginxReverseHttp2, null));
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http2", ProbeMode.HaproxyReverseHttp2, null));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http2", ProbeMode.EnvoyReverseHttp2, null));
        arms.Add(new("yarp-reverse-http2", ProbeMode.YarpReverseHttp2, null));
        arms.Add(new("twp-reverse-http2-cleartext", ProbeMode.ReverseHttp2Cleartext, null));

        // Block C — H3 → H1 cleartext (QuicListener skip happens in RunAsync RemoveAll)
        if (nginxHttp3Available)
            arms.Add(new("nginx-reverse-http3-cleartext", ProbeMode.NginxReverseHttp3Cleartext, null));
        if (haproxyHttp3Available)
            arms.Add(new("haproxy-reverse-http3-cleartext", ProbeMode.HaproxyReverseHttp3Cleartext, null));
        if (envoyHttp3Available)
            arms.Add(new("envoy-reverse-http3-cleartext", ProbeMode.EnvoyReverseHttp3Cleartext, null));
        arms.Add(new("yarp-reverse-http3-cleartext", ProbeMode.YarpReverseHttp3Cleartext, null));
        arms.Add(new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null));

        return arms;
    }

    private static IReadOnlyList<ArmSpec> BuildTlsCostArms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable)
    {
        var tinyKa = WorkloadOptions.ForTlsKeepAlive(WorkloadOptions.TinyJsonBytes);
        var tinyNc = WorkloadOptions.ForTlsNewConnection();
        var tinyResume = WorkloadOptions.ForTlsResume();
        var tinyKa12 = WorkloadOptions.ForTls12KeepAlive();
        var tinyNc12 = WorkloadOptions.ForTls12NewConnection();
        var tiny10Close = WorkloadOptions.ForHttp10Close();
        var largeKa = WorkloadOptions.ForTlsKeepAlive(256 * 1024);

        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1-tls-ka-tiny", ProbeMode.ReverseHttp1Tls, null, tinyKa),
            new("twp-reverse-http1-tls-nc-tiny", ProbeMode.ReverseHttp1Tls, null, tinyNc),
            new("twp-reverse-http1-tls-nc-resume", ProbeMode.ReverseHttp1Tls, null, tinyResume),
            new("twp-reverse-http1-tls12-ka-tiny", ProbeMode.ReverseHttp1Tls, null, tinyKa12),
            new("twp-reverse-http1-tls12-nc-tiny", ProbeMode.ReverseHttp1Tls, null, tinyNc12),
            // The shipped CLI daemon, not the embedded host: a standalone reverse-proxy peer row must
            // measure the shipping binary and its shipping defaults, the same way every other
            // standalone reverse-proxy row does.
            new("twp-cli-reverse-http10-close", ProbeMode.TwpCliReverseHttp1, null, tiny10Close),
            new("twp-reverse-http1-tls-ka-256k", ProbeMode.ReverseHttp1Tls, null, largeKa),
            // The TLS 1.2 and close-after-response rows need a same-wire peer, or the row has no
            // ratio at all. YARP honors TWP_RPS_TLS12 for its listener and serves `Connection: close`
            // on its cleartext H1 listener, so both shapes stay a real pair.
            new("yarp-reverse-http1-tls12-ka-tiny", ProbeMode.YarpReverseHttp1Tls, null, tinyKa12),
            new("yarp-reverse-http1-tls12-nc-tiny", ProbeMode.YarpReverseHttp1Tls, null, tinyNc12),
            new("yarp-reverse-http10-close", ProbeMode.YarpReverseHttp1, null, tiny10Close)
        };

        // The shipped CLI beside the library on the resumption row: PSK reuse depends on the listener
        // TLS implementation, so the daemon has to be measured on the same wire.
        arms.Add(new("twp-cli-reverse-http1-tls-nc-resume", ProbeMode.TwpCliReverseHttp1Tls, null, tinyResume));

        AppendTlsCostPeers(arms, "yarp", ProbeMode.YarpReverseHttp1Tls, tinyKa, tinyNc, tinyResume, largeKa);
        if (nginxAvailable)
            AppendTlsCostPeers(arms, "nginx", ProbeMode.NginxReverseHttp1Tls, tinyKa, tinyNc, tinyResume, largeKa);
        if (haproxyAvailable)
            AppendTlsCostPeers(arms, "haproxy", ProbeMode.HaproxyReverseHttp1Tls, tinyKa, tinyNc, tinyResume, largeKa);
        if (envoyAvailable)
            AppendTlsCostPeers(arms, "envoy", ProbeMode.EnvoyReverseHttp1Tls, tinyKa, tinyNc, tinyResume, largeKa);
        return arms;
    }

    /// <summary>
    /// Append one peer's <c>compare-tls-cost</c> rows in the TWP order, so each peer sits directly
    /// after the row it is divided by inside the same comparison group. The TLS 1.2 rows are
    /// left to TWP and YARP: the native peers here are configured TLS 1.3-only on purpose, so a
    /// 1.2 client against them would measure a failed handshake rather than a TLS cost.
    /// </summary>
    private static void AppendTlsCostPeers(List<ArmSpec> arms, string peer, ProbeMode mode,
        WorkloadOptions tinyKa, WorkloadOptions tinyNc, WorkloadOptions tinyResume, WorkloadOptions largeKa)
    {
        var rows = new (string Suffix, WorkloadOptions Workload)[]
        {
            ("ka-tiny", tinyKa),
            ("nc-tiny", tinyNc),
            ("nc-resume", tinyResume),
            ("ka-256k", largeKa)
        };
        foreach (var (suffix, workload) in rows)
        {
            var name = $"{peer}-reverse-http1-tls-{suffix}";
            var anchor = $"twp-reverse-http1-tls-{suffix}";
            var index = arms.FindIndex(a => a.Name == anchor);
            if (index >= 0)
                arms.Insert(index + 1, new(name, mode, null, workload));
            else
                arms.Add(new(name, mode, null, workload));
        }
    }

    private static IReadOnlyList<ArmSpec> BuildArchArms(bool nginxAvailable, bool nginxHttp3Available,
        bool haproxyAvailable, bool haproxyHttp3Available, bool envoyAvailable, bool envoyHttp3Available)
    {
        var slow = WorkloadOptions.ForSlowConsumer();
        var early = WorkloadOptions.ForEarlyResponse();
        var duplex = WorkloadOptions.ForDuplexH2();
        var ws = WorkloadOptions.ForWebSocket();
        var arms = new List<ArmSpec>();
        arms.AddRange(HeavierReverseArms(nginxAvailable, nginxHttp3Available, haproxyAvailable, haproxyHttp3Available,
            envoyAvailable, envoyHttp3Available, slow, "slow256k"));
        arms.AddRange(HeavierReverseArms(nginxAvailable, nginxHttp3Available, haproxyAvailable, haproxyHttp3Available,
            envoyAvailable, envoyHttp3Available, early, "early64k"));
        arms.Add(new("twp-reverse-http2-duplex-h2", ProbeMode.ReverseHttp2, null, duplex));
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http2-duplex-h2", ProbeMode.HaproxyReverseHttp2ToHttps, null, duplex));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http2-duplex-h2", ProbeMode.EnvoyReverseHttp2ToHttps, null, duplex));
        arms.Add(new("yarp-reverse-http2-to-https-duplex-h2", ProbeMode.YarpReverseHttp2ToHttps, null, duplex));
        arms.Add(new("twp-reverse-http1-tls-duplex-ws", ProbeMode.ReverseHttp1Tls, null, ws));
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http1-tls-duplex-ws", ProbeMode.NginxReverseHttp1Tls, null, ws));
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http1-tls-duplex-ws", ProbeMode.HaproxyReverseHttp1Tls, null, ws));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http1-tls-duplex-ws", ProbeMode.EnvoyReverseHttp1Tls, null, ws));
        arms.Add(new("yarp-reverse-http1-tls-duplex-ws", ProbeMode.YarpReverseHttp1Tls, null, ws));
        return arms;
    }

    /// <summary>
    /// <c>compare-bulk</c>: a 4 MiB body in each direction on the four headline wires. The body is
    /// far past one pooled buffer, so the arm measures the streamed relay instead of a coalesced
    /// small response. H3 is download-only: a QUIC upload row would measure the client's
    /// hand-written stream write, not the proxy.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildBulkArms(bool haproxyAvailable, bool envoyAvailable,
        bool pingoraAvailable = false)
    {
        var download = WorkloadOptions.ForBulkDownload(BulkBodyBytes);
        var upload = WorkloadOptions.ForBulkUpload(BulkBodyBytes);
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1-tls-bulk4m", ProbeMode.ReverseHttp1Tls, null, download),
            // The shipped CLI on the same wire, so the standalone reverse-proxy comparison is
            // library vs `titanium run` vs peer on one VM rather than three separate runs.
            new("twp-cli-reverse-http1-tls-bulk4m", ProbeMode.TwpCliReverseHttp1Tls, null, download),
            new("twp-reverse-http2-cleartext-bulk4m", ProbeMode.ReverseHttp2Cleartext, null, download),
            new("twp-reverse-http2-bulk4m", ProbeMode.ReverseHttp2, null, download),
            new("twp-reverse-http3-cleartext-bulk4m", ProbeMode.ReverseHttp3Cleartext, null, download),
            new("twp-reverse-http1-tls-upload4m", ProbeMode.ReverseHttp1Tls, null, upload),
            new("twp-cli-reverse-http1-tls-upload4m", ProbeMode.TwpCliReverseHttp1Tls, null, upload),
            new("twp-reverse-http2-cleartext-upload4m", ProbeMode.ReverseHttp2Cleartext, null, upload),
            new("twp-reverse-http3-cleartext-upload4m", ProbeMode.ReverseHttp3Cleartext, null, upload)
        };
        if (haproxyAvailable)
        {
            // H2 TLS→H1c and H2 TLS→H2 TLS are separate wiki rows, so their peer arms must not
            // share a name: `*-reverse-http2-*` is the H1-origin row (same as compare-bodies), and
            // `*-reverse-http2-to-https-*` is the re-encrypting row that YARP's arm already names.
            arms.Add(new("haproxy-reverse-http2-bulk4m", ProbeMode.HaproxyReverseHttp2, null, download));
            arms.Add(new("haproxy-reverse-http2-to-https-bulk4m", ProbeMode.HaproxyReverseHttp2ToHttps, null,
                download));
            arms.Add(new("haproxy-reverse-http2-upload4m", ProbeMode.HaproxyReverseHttp2, null, upload));
            arms.Add(new("haproxy-reverse-http2-to-https-upload4m", ProbeMode.HaproxyReverseHttp2ToHttps, null,
                upload));
        }

        if (envoyAvailable)
        {
            arms.Add(new("envoy-reverse-http2-bulk4m", ProbeMode.EnvoyReverseHttp2, null, download));
            arms.Add(new("envoy-reverse-http2-to-https-bulk4m", ProbeMode.EnvoyReverseHttp2ToHttps, null, download));
            arms.Add(new("envoy-reverse-http2-upload4m", ProbeMode.EnvoyReverseHttp2, null, upload));
            arms.Add(new("envoy-reverse-http2-to-https-upload4m", ProbeMode.EnvoyReverseHttp2ToHttps, null, upload));
        }

        arms.Add(new("yarp-reverse-http1-tls-bulk4m", ProbeMode.YarpReverseHttp1Tls, null, download));
        arms.Add(new("yarp-reverse-http2-bulk4m", ProbeMode.YarpReverseHttp2, null, download));
        arms.Add(new("yarp-reverse-http2-to-https-bulk4m", ProbeMode.YarpReverseHttp2ToHttps, null, download));
        arms.Add(new("yarp-reverse-http3-cleartext-bulk4m", ProbeMode.YarpReverseHttp3Cleartext, null, download));
        arms.Add(new("yarp-reverse-http1-tls-upload4m", ProbeMode.YarpReverseHttp1Tls, null, upload));
        arms.Add(new("yarp-reverse-http2-upload4m", ProbeMode.YarpReverseHttp2, null, upload));
        arms.Add(new("yarp-reverse-http3-cleartext-upload4m", ProbeMode.YarpReverseHttp3Cleartext, null, upload));
        if (pingoraAvailable)
            arms.Add(new("pingora-reverse-http2-to-https-bulk4m", ProbeMode.PingoraReverseHttp2ToHttps, null,
                download));
        return arms;
    }

    /// <summary>
    /// <c>compare-sse</c>: <c>text/event-stream</c> with eight flushed small events. This is the
    /// anti-coalescing shape — a relay that buffers the body before forwarding shows up as a much
    /// lower event rate than one that forwards each flush.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildSseArms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable)
    {
        var sse = WorkloadOptions.ForServerSentEvents();
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1-tls-sse", ProbeMode.ReverseHttp1Tls, null, sse),
            new("twp-reverse-http2-cleartext-sse", ProbeMode.ReverseHttp2Cleartext, null, sse),
            new("twp-reverse-http3-cleartext-sse", ProbeMode.ReverseHttp3Cleartext, null, sse)
        };
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http2-sse", ProbeMode.NginxReverseHttp2, null, sse));
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http2-sse", ProbeMode.HaproxyReverseHttp2, null, sse));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http2-sse", ProbeMode.EnvoyReverseHttp2, null, sse));
        arms.Add(new("yarp-reverse-http1-tls-sse", ProbeMode.YarpReverseHttp1Tls, null, sse));
        arms.Add(new("yarp-reverse-http2-sse", ProbeMode.YarpReverseHttp2, null, sse));
        arms.Add(new("yarp-reverse-http3-cleartext-sse", ProbeMode.YarpReverseHttp3Cleartext, null, sse));
        return arms;
    }

    /// <summary>
    /// <c>compare-headers</c>: a 4 KiB request header and a 4 KiB response header on the four
    /// headline wires, so the HPACK/H1 header path is measured with realistic header blocks.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildHeaderArms(bool nginxAvailable, bool haproxyAvailable,
        bool envoyAvailable)
    {
        var headers = WorkloadOptions.ForLargeHeaders();
        var arms = new List<ArmSpec>
        {
            new("twp-reverse-http1-tls-hdr4k", ProbeMode.ReverseHttp1Tls, null, headers),
            new("twp-reverse-http2-cleartext-hdr4k", ProbeMode.ReverseHttp2Cleartext, null, headers),
            new("twp-reverse-http2-hdr4k", ProbeMode.ReverseHttp2, null, headers),
            new("twp-reverse-http3-cleartext-hdr4k", ProbeMode.ReverseHttp3Cleartext, null, headers)
        };
        if (nginxAvailable)
            arms.Add(new("nginx-reverse-http2-hdr4k", ProbeMode.NginxReverseHttp2, null, headers));
        if (haproxyAvailable)
            arms.Add(new("haproxy-reverse-http2-hdr4k", ProbeMode.HaproxyReverseHttp2, null, headers));
        if (envoyAvailable)
            arms.Add(new("envoy-reverse-http2-hdr4k", ProbeMode.EnvoyReverseHttp2, null, headers));
        arms.Add(new("yarp-reverse-http1-tls-hdr4k", ProbeMode.YarpReverseHttp1Tls, null, headers));
        arms.Add(new("yarp-reverse-http2-hdr4k", ProbeMode.YarpReverseHttp2, null, headers));
        arms.Add(new("yarp-reverse-http2-to-https-hdr4k", ProbeMode.YarpReverseHttp2ToHttps, null, headers));
        arms.Add(new("yarp-reverse-http3-cleartext-hdr4k", ProbeMode.YarpReverseHttp3Cleartext, null, headers));
        return arms;
    }

    /// <summary>
    /// <c>compare-tunnels</c>: opaque tunnels, explicit forward, and an upstream hop, library host
    /// beside its shipped-CLI twin.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildTunnelArms()
    {
        var connect = WorkloadOptions.ForTunnel(TunnelKind.HttpConnect);
        var socks4 = WorkloadOptions.ForTunnel(TunnelKind.Socks4);
        var socks = WorkloadOptions.ForTunnel(TunnelKind.Socks5);
        var masque = WorkloadOptions.ForTunnel(TunnelKind.MasqueConnectUdp);
        return
        [
            new("twp-connect-tunnel", ProbeMode.ConnectTunnel, null, connect),
            new("twp-cli-connect-tunnel", ProbeMode.TwpCliConnectTunnel, null, connect),
            new("twp-socks4-tunnel", ProbeMode.Socks4Tunnel, null, socks4),
            new("twp-cli-socks4-tunnel", ProbeMode.TwpCliSocks4Tunnel, null, socks4),
            new("twp-socks5-tunnel", ProbeMode.Socks5Tunnel, null, socks),
            new("twp-cli-socks5-tunnel", ProbeMode.TwpCliSocks5Tunnel, null, socks),
            new("twp-masque-connect-udp", ProbeMode.MasqueConnectUdp, null, masque),
            new("twp-cli-masque-connect-udp", ProbeMode.TwpCliMasqueConnectUdp, null, masque),
            new("twp-forward-http1", ProbeMode.ForwardHttp1, null),
            new("twp-cli-forward-http1", ProbeMode.TwpCliForwardHttp1, null),
            new("twp-forward-https", ProbeMode.ForwardHttps, null),
            new("twp-cli-forward-https", ProbeMode.TwpCliForwardHttps, null),
            new("twp-upstream-chain-http1", ProbeMode.UpstreamChainHttp1, null),
            new("twp-cli-upstream-chain-http1", ProbeMode.TwpCliUpstreamChainHttp1, null)
        ];
    }

    /// <summary>
    /// <c>compare-scale</c>: Tier-3 nightly shapes. Held-open connection mass, an abort storm whose
    /// descriptor/RSS growth is asserted, and the <c>Expect: 100-continue</c> handshake.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildScaleArms()
    {
        var mixed = WorkloadOptions.ForScaleMixed(ScaleLoadGenerator.MixedIdleConnections,
            ScaleLoadGenerator.MixedActiveWorkers);
        var abort = WorkloadOptions.ForClientAbortStorm();
        var expect = WorkloadOptions.ForExpectContinue();
        return
        [
            new("twp-reverse-http1-tls-c2048-mixed", ProbeMode.ReverseHttp1Tls, null, mixed),
            new("twp-cli-reverse-http1-tls-c2048-mixed", ProbeMode.TwpCliReverseHttp1Tls, null, mixed),
            new("twp-reverse-http1-tls-abort-storm", ProbeMode.ReverseHttp1Tls, null, abort),
            new("twp-cli-reverse-http1-tls-abort-storm", ProbeMode.TwpCliReverseHttp1Tls, null, abort),
            new("twp-reverse-http1-tls-expect-continue", ProbeMode.ReverseHttp1Tls, null, expect),
            new("twp-cli-reverse-http1-tls-expect-continue", ProbeMode.TwpCliReverseHttp1Tls, null, expect)
        ];
    }

    /// <summary>
    /// <c>compare-managed-vs-platform</c>: the three rows <c>validate-managed-vs-platform.ps1</c>
    /// scores, with no peers. Run the same mode twice — once on the shipping managed stack and once
    /// with <c>--platform-stack</c> — and the script pairs the two CSVs.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildManagedVsPlatformArms() =>
    [
        new("twp-reverse-http1-tls", ProbeMode.ReverseHttp1Tls, null),
        new("twp-reverse-http2", ProbeMode.ReverseHttp2, null),
        new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null)
    ];

    /// <summary>
    /// <c>compare-cli</c>: the four standalone reverse wires, library arm beside its shipped-CLI
    /// twin. Each pair lands in one comparison group (<c>h1c-h1c</c>, <c>h1tls-h1c</c>,
    /// <c>h2tls-h2tls</c>, <c>h3-h1c</c>), so <c>validate-arm-shards.ps1</c> can assert the CLI
    /// twins are wired and sharded with the library arm they are divided by.
    /// </summary>
    private static IReadOnlyList<ArmSpec> BuildCliParityArms() =>
    [
        new("twp-reverse-http1", ProbeMode.ReverseHttp1, null),
        new("twp-cli-reverse-http1", ProbeMode.TwpCliReverseHttp1, null),
        new("twp-reverse-http1-tls", ProbeMode.ReverseHttp1Tls, null),
        new("twp-cli-reverse-http1-tls", ProbeMode.TwpCliReverseHttp1Tls, null),
        new("twp-reverse-http2", ProbeMode.ReverseHttp2, null),
        new("twp-cli-reverse-http2", ProbeMode.TwpCliReverseHttp2, null),
        new("twp-reverse-http3-cleartext", ProbeMode.ReverseHttp3Cleartext, null),
        new("twp-cli-reverse-http3-cleartext", ProbeMode.TwpCliReverseHttp3Cleartext, null)
    ];

    private sealed record ArmPeakResult(double PeakRps, long? RssPeakBytes, double? CpuAvgPct);

    /// <summary>
    /// Keep comparison groups (wiki rows) assigned to shard <paramref name="shardIndex"/> of
    /// <paramref name="shardCount"/> (1-based). Groups are first-seen order; group k → shard
    /// (k % n) + 1. Preserves original arm order inside the shard so peers stay back-to-back.
    /// </summary>
    /// <summary>
    /// Within each comparison group, run nginx peers last so a macOS nginx wedge cannot
    /// prevent TWP/YARP (and other natives) from writing CSV rows for that wiki row.
    /// </summary>
    private static List<ArmSpec> MoveNginxArmsLastWithinGroups(List<ArmSpec> arms)
    {
        var result = new List<ArmSpec>(arms.Count);
        var i = 0;
        while (i < arms.Count)
        {
            var key = ComparisonGroup.Key(arms[i].Mode, arms[i].Name);
            var group = new List<ArmSpec>();
            while (i < arms.Count &&
                   string.Equals(ComparisonGroup.Key(arms[i].Mode, arms[i].Name), key, StringComparison.Ordinal))
            {
                group.Add(arms[i++]);
            }

            result.AddRange(group.Where(a => !a.Name.StartsWith("nginx-", StringComparison.Ordinal)));
            result.AddRange(group.Where(a => a.Name.StartsWith("nginx-", StringComparison.Ordinal)));
        }

        return result;
    }

    /// <summary>
    /// <c>--arm-contains</c> filter: comma-separated alternatives, any match keeps the arm.
    /// A trailing <c>$</c> anchors that alternative to the end of the arm name.
    /// </summary>
    internal static bool ArmNameMatches(string armName, string filter)
    {
        foreach (var raw in filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.EndsWith('$'))
            {
                if (raw.Length > 1 && armName.EndsWith(raw[..^1], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (armName.Contains(raw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Stable partition: every non-nginx arm first, then every nginx arm. Used after sharding.
    /// </summary>
    private static List<ArmSpec> MoveNginxArmsToEnd(List<ArmSpec> arms)
    {
        var nonNginx = arms.Where(a => !a.Name.StartsWith("nginx-", StringComparison.Ordinal)).ToList();
        var nginx = arms.Where(a => a.Name.StartsWith("nginx-", StringComparison.Ordinal)).ToList();
        if (nginx.Count == 0)
            return arms;
        nonNginx.AddRange(nginx);
        return nonNginx;
    }

    private static List<ArmSpec> ApplyArmShard(List<ArmSpec> arms, ProbeMode mode, int shardIndex, int shardCount)
    {
        // Edition rows share their baseline arm, so sharding by arm key would split a row from the
        // baseline it is divided by (every edition arm is its own Key group). Shard whole rows in
        // EditionGroups order — the order --print-groups lists them — and keep every arm of the
        // selected rows. Guarded on the mode: library arm names such as twp-reverse-http1 also
        // appear in edition rows, and that must not divert a compare-product shard.
        if (mode == ProbeMode.CompareEditions)
        {
            var rowKeys = ComparisonGroup.EditionRowKeysForArms(arms.Select(a => a.Name).ToList());
            if (rowKeys.Count > 0)
            {
                var names = ComparisonGroup.EditionArmsForShard(rowKeys, shardIndex, shardCount);
                var set = new HashSet<string>(names, StringComparer.Ordinal);
                // Arms in no edition row belong to no wiki row; keep them on shard 1 only so the
                // union of all shards still equals the mode's full arm list.
                return arms.Where(a =>
                    set.Contains(a.Name)
                    || (shardIndex == 1 && !ComparisonGroup.ArmIsEditionGroupMember(a.Name))).ToList();
            }
        }

        return ComparisonGroup.ApplyShard(arms, a => ComparisonGroup.Key(a.Mode, a.Name), shardIndex, shardCount);
    }

    private static List<ArmSpec> ApplyArmGroup(List<ArmSpec> arms, string groupKey)
    {
        if (ComparisonGroup.TryEditionArms(groupKey, out var names))
        {
            var set = new HashSet<string>(names, StringComparer.Ordinal);
            return arms.Where(a => set.Contains(a.Name)).ToList();
        }

        return ComparisonGroup.ApplyGroup(arms, a => ComparisonGroup.Key(a.Mode, a.Name), groupKey);
    }

    /// <summary>
    /// Periodic "still alive" line so GHA log tails show progress when a measure step is long.
    /// </summary>
    private static Task StartArmHeartbeat(string armName, Stopwatch rampClock, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                    $"  heartbeat arm={armName} elapsed={rampClock.Elapsed.TotalMinutes:F1}m"));
            }
        }, cancellationToken);

    /// <summary>
    /// Best-effort cleanup of orphaned peer binaries between arms on macOS. A wedged leftover
    /// nginx/haproxy/envoy can starve the 3-core / 7 GiB GHA runner and trigger lost-communication.
    /// </summary>
    private static void SweepMacStrayPeers()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return;

        foreach (var name in new[] { "nginx", "haproxy", "envoy" })
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "/usr/bin/pkill",
                    Arguments = "-x " + name,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                });
                p?.WaitForExit(3000);
            }
            catch
            {
                // best effort
            }
        }
    }

    /// <summary>
    /// Budget: child start + one full concurrency ramp (warmup+measure+overhead per step) + margin.
    /// Floor 8m so short local smokes still tolerate cold starts; cap 25m so GHA cannot stall for hours.
    /// </summary>
    private static TimeSpan ComputeDefaultArmTimeout(RampOptions options)
    {
        var steps = Math.Max(1, options.ConcurrencySteps.Length);
        var perStep = options.Warmup + options.StepDuration + TimeSpan.FromSeconds(45);
        var budget = TimeSpan.FromSeconds(90) + TimeSpan.FromTicks(perStep.Ticks * steps) + TimeSpan.FromMinutes(2);
        if (budget < TimeSpan.FromMinutes(8))
            budget = TimeSpan.FromMinutes(8);
        if (budget > TimeSpan.FromMinutes(25))
            budget = TimeSpan.FromMinutes(25);
        return budget;
    }

    private static async Task<ArmPeakResult> RunArmAsync(ArmSpec arm, RampOptions options, StreamWriter csv,
        string? nginxVersionHint, string? haproxyVersionHint, string? envoyVersionHint,
        LsassCpuSampler? lsass, double lsassBaselineBusyCores, bool expectedManagedClientTls,
        CancellationToken cancellationToken)
    {
        var workload = arm.Workload ?? options.Workload;
        var maxCached = arm.MaxCachedConnections ?? options.MaxCachedConnections;
        await using var stack = await ChildProcessStack.StartAsync(arm.Mode, options.NginxPath, options.HaproxyPath,
            options.EnvoyPath, maxCached, cancellationToken, workload, arm.EnableHttpInterception,
            arm.MutateHttpInterception);
        var nginxVersion = stack.NginxVersion ?? nginxVersionHint;
        var haproxyVersion = stack.HaproxyVersion ?? haproxyVersionHint;
        var envoyVersion = stack.EnvoyVersion ?? envoyVersionHint;

        if (!string.IsNullOrWhiteSpace(stack.AuthorizationBearer))
        {
            workload = workload.WithExtraHeaders(new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer " + stack.AuthorizationBearer
            });
        }

        using var scrapeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? scrapeTask = null;
        if (arm.BackgroundControlPlaneScrape && !string.IsNullOrWhiteSpace(stack.ControlPlaneUrl))
        {
            scrapeTask = RunControlPlaneScrapeLoopAsync(stack.ControlPlaneUrl!,
                stack.ControlPlaneSecret ?? TitaniumCliHost.ControlPlaneSharedSecret, scrapeCts.Token,
                stack.DashboardUrl);
            ProbeLog.Info(string.IsNullOrWhiteSpace(stack.DashboardUrl)
                ? "  background control-plane scrape every 10s (/v1/snapshot)"
                : "  background control-plane scrape every 10s (/v1/snapshot + dashboard /metrics)");
        }

        if (arm.WarmCacheFirst)
        {
            ProbeLog.Info("  warming response cache before ramp...");
            var warmOpts = new LoadRequestOptions
            {
                Target = stack.TargetUri,
                HttpVersion = stack.RequestHttpVersion,
                VersionPolicy = stack.VersionPolicy,
                Workload = workload
            };
            await EmbeddedLoadGenerator.WarmupAsync(warmOpts, concurrency: 4, TimeSpan.FromSeconds(3),
                cancellationToken);
        }

        var p99Slo = workload.ResolveP99SloMs(options.Http1P99MsSlo, options.Http2P99MsSlo,
            options.Http3P99MsSlo, options.HttpsMitmP99MsSlo, arm.Mode);

        LossyTcpLink? tcpLink = null;
        LossyUdpLink? udpLink = null;
        Uri targetUri = stack.TargetUri;
        IReadOnlyList<Uri>? targetUris = stack.TargetUris.Count > 1 ? stack.TargetUris : null;
        int? quicPort = stack.QuicPort;
        var stackUsesQuicGenerator = string.Equals(stack.LoadGenerator, "quic-http3",
            StringComparison.OrdinalIgnoreCase);
        var http3Client = stack.RequestHttpVersion.Major >= 3;
        // Lossy H3: force raw QuicConnection client. HttpClient+UDP-shim works on Linux/laptop
        // but collapses on windows-latest GHA (sustain ~1).
        var forceLossyQuicGenerator = workload.IsLossy && http3Client;
        var clientProcessMetrics = arm.Mode is ProbeMode.OriginDirectH1Tls or ProbeMode.OriginDirectH2Tls
            or ProbeMode.OriginDirectH3;

        try
        {
            if (workload.IsLossy)
            {
                var backendQuicPort = stack.QuicPort ?? (http3Client ? stack.TargetUri.Port : (int?)null);
                if ((stackUsesQuicGenerator || http3Client) && backendQuicPort is > 0)
                {
                    udpLink = LossyUdpLink.Start(backendQuicPort.Value, workload.DelayMs, workload.LossPercent);
                    quicPort = udpLink.Port;
                    // Log URI points at the shim; quic-http3 dials quicPort directly.
                    targetUri = new Uri(udpLink.ListenUrlHttps);
                    targetUris = null;

                    ProbeLog.Info(
                        $"  lossy-udp port={udpLink.Port} -> quic={backendQuicPort} delay={workload.DelayMs}ms (not applied; MsQuic) loss={workload.LossPercent}%");
                }
                else
                {
                    tcpLink = LossyTcpLink.Start(stack.TargetUri, workload.DelayMs, workload.LossPercent);
                    var scheme = stack.TargetUri.Scheme;
                    targetUri = new Uri(tcpLink.ListenUrlForScheme(scheme));
                    targetUris = null;
                    ProbeLog.Info(
                        $"  lossy-tcp port={tcpLink.Port} -> {stack.TargetUrl} delay={workload.DelayMs}ms loss={workload.LossPercent}%");
                }
            }

            LoadResult? lastGood = null;
            LoadResult? peak = null;
            ProcessResourceSample? peakResources = null;
            var lastGoodConcurrency = 0;
            // -1 = inactive; after first SLO fail with a prior pass, set to 1 (one more step) then 0 (stop).
            var stopOnSloFailStepsRemaining = -1;
            // A window that completed nothing is a wedged generator, not a breaking point. Retry it,
            // and never let it end the arm: the gate reads c=64 only, so stopping early turns a
            // harness stall into "missing data (partial pair in CSV)" and fails the release.
            const int InconclusiveRetryLimit = 3;
            var discoveryRewritten = false;

            var useQuic = (stackUsesQuicGenerator || forceLossyQuicGenerator) && quicPort is > 0;
            var useGrpc = workload.IsGrpc;
            var useBombardier = !useGrpc && string.Equals(arm.PreferredGenerator, BombardierLoadGenerator.GeneratorName,
                StringComparison.OrdinalIgnoreCase);
            // The generator label must name the shape that will actually run, so a tunnel or scale row
            // is never mislabelled as the tiny-GET HttpClient generator in the CSV or a gate.
            var generatorLabel = workload.IsTunnel
                ? TunnelLoadGenerator.GeneratorName(workload.TunnelKind)
                : workload.IsExpectContinue
                    ? Http1RawLoadGenerator.ExpectContinueGeneratorName
                    : workload.IsHttp10Close
                        ? Http1RawLoadGenerator.Http10GeneratorName
                        : useQuic
                            ? "quic-http3"
                            : useGrpc
                                ? GrpcLoadGenerator.GeneratorName(workload.GrpcMode)
                                : useBombardier
                                    ? BombardierLoadGenerator.GeneratorName
                                    : EmbeddedLoadGenerator.UseManagedClientTls
                                        ? EmbeddedLoadGenerator.ManagedGeneratorName
                                        : EmbeddedLoadGenerator.DotNetGeneratorName;
            var loadOptions = new LoadRequestOptions
            {
                Target = targetUri,
                Targets = targetUris,
                ExplicitProxyUrl = stack.ExplicitProxyUrl,
                HttpVersion = stack.RequestHttpVersion,
                VersionPolicy = stack.VersionPolicy,
                Workload = workload,
                TunnelTarget = stack.TunnelTargetPort is int tunnelPort
                    ? new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, tunnelPort)
                    : null,
                SampledProcessId = stack.ProxyProcessId
            };

            // Column names stay proxy_*; origin-direct samples the origin child PID.
            // The handler-direct arms measure the load-generator process itself and write the
            // client_* columns, never the origin child.
            var samplePid = clientProcessMetrics
                ? Environment.ProcessId
                : stack.IsOriginDirect ? stack.OriginProcessId : stack.ProxyProcessId;
            var sampleDescendants = !clientProcessMetrics;

            // Proxy-only RSS: child-proxy arms (CLI / native peers) sample the child tree so the
            // serve-proxy host's own RSS is excluded. In-host proxies keep the host tree and are
            // flagged as host-included in the CSV.
            var proxyMemoryPlan = clientProcessMetrics
                ? new ProxyMemoryPlan(null, IncludesServeProxyHost: false)
                : ProxyMemorySampling.Plan(stack.ProxyProcessId, stack.ProxyChildProcessId,
                    stack.IsOriginDirect ? stack.OriginProcessId : null);
            var proxyOnlyPid = proxyMemoryPlan.Pid;
            var separateProxyOnlySample = proxyOnlyPid is int plannedPid
                && (plannedPid != samplePid || !sampleDescendants);

            ProbeLog.Info(
                $"  target={targetUri} workload={workload.Suffix} proxy={(stack.ExplicitProxyUrl ?? "(direct-to-listen)")} http={stack.RequestHttpVersion} generator={generatorLabel} maxCached={(maxCached?.ToString() ?? "default")}");
            if (clientProcessMetrics)
            {
                ProbeLog.Info($"  attach: client-only pid={samplePid}");
            }
            else if (stack.IsOriginDirect)
            {
                ProbeLog.Info($"  attach: origin-only pid={stack.OriginProcessId}");
            }
            else if (stack.IsCombinedServe)
            {
                ProbeLog.Info(
                    $"  attach: combined --serve pid={stack.ProxyProcessId} (origin+proxy same process; traces mix Kestrel origin with TWP)");
            }
            else
            {
                ProbeLog.Info(
                    $"  attach: split origin pid={stack.OriginProcessId} proxy pid={stack.ProxyProcessId}");
            }

            await TlsParityProbe.ProbeAsync(arm.Name, stack.TargetUri, stack.RequestHttpVersion,
                stack.VersionPolicy, stack.ExplicitProxyUrl, useBombardier,
                EmbeddedLoadGenerator.UsesTls12(workload), cancellationToken);

            // A window that finishes with nothing completed and nothing counted is the measure
            // token cancelling in-flight work, not an SLO miss. Re-measure that step once.
            async Task<(LoadResult Result, ProcessResourceSample? Resources, ProcessResourceSample? ProxyOnlyResources, LsassCpuSample? Lsass, long? TreeUniqueRssPeak)> MeasureOnceAsync(int stepConcurrency)
            {
                ProbeLog.Info($"  measure c={stepConcurrency} for {options.StepDuration.TotalSeconds:F0}s...");

                // Handshake (new-connection TLS) arms are p99-tight on a 4-core macOS, and the 200 ms
                // polling sampler steals CPU from the very handshakes being timed. They are measured with
                // a start/end Process.TotalProcessorTime delta instead: two reads of the tree, no polling
                // at all. The end read doubles as the RSS figure. Sampling the CPU for a second *after* the
                // window ended was worse than the polling it replaced — it charged teardown, connection
                // draining, and the next step's setup to the arm, so a handshake row reported a CPU cost
                // that no request ever incurred.
                var handshakeWindow = workload.IsHandshake;
                var sampledBefore = handshakeWindow && samplePid is int beforePid
                    ? ProcessResourceSampler.Capture(beforePid, sampleDescendants)
                    : null;
                var proxyOnlyBefore = handshakeWindow && separateProxyOnlySample
                    ? ProcessResourceSampler.Capture(proxyOnlyPid!.Value, includeDescendants: true)
                    : null;
                var treeUniquePid = proxyMemoryPlan.Pid;
                var treeUniqueSupported = ProcessResourceSampler.TreeUniqueRssSupported;
                var treeUniqueBefore = handshakeWindow && treeUniqueSupported && treeUniquePid is int beforeTuPid
                    ? ProcessResourceSampler.CaptureTreeUniqueRss(beforeTuPid, includeDescendants: true)
                    : null;
                var measureClock = handshakeWindow ? Stopwatch.StartNew() : null;
                var lsassBefore = lsass?.Capture();
                var windowClock = Stopwatch.StartNew();

                Task<LoadResult> measureTask;
                if (useQuic)
                {
                    var ep = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, quicPort!.Value);
                    var authority = ResolveQuicAuthority(arm.Mode, stack);
                    measureTask = QuicHttp3LoadGenerator.RunAsync(ep, "localhost", authority,
                        stepConcurrency, options.StepDuration, cancellationToken, workload);
                }
                else if (useGrpc)
                {
                    measureTask = GrpcLoadGenerator.RunAsync(targetUri, stepConcurrency, options.StepDuration,
                        cancellationToken);
                }
                else if (useBombardier)
                {
                    measureTask = BombardierLoadGenerator.RunAsync(targetUri, stepConcurrency, options.StepDuration,
                        workload, cancellationToken);
                }
                else
                {
                    measureTask = EmbeddedLoadGenerator.RunAsync(loadOptions, stepConcurrency, options.StepDuration,
                        cancellationToken);
                }

                Task<ProcessResourceSample?>? sampleTask = !handshakeWindow && samplePid is int pid
                    ? ProcessResourceSampler.SampleDuringAsync(pid, options.StepDuration, cancellationToken,
                        sampleDescendants)
                    : null;
                Task<ProcessResourceSample?>? proxyOnlyTask = !handshakeWindow && separateProxyOnlySample
                    ? ProcessResourceSampler.SampleDuringAsync(proxyOnlyPid!.Value, options.StepDuration,
                        cancellationToken, includeDescendants: true)
                    : null;
                Task<long?>? treeUniqueTask = !handshakeWindow && treeUniqueSupported
                                              && treeUniquePid is int tuPid
                    ? ProcessResourceSampler.SampleTreeUniqueRssPeakDuringAsync(tuPid, options.StepDuration,
                        cancellationToken, includeDescendants: true)
                    : null;

                // Bound the measure even if the generator ignores CancellationToken (MsQuic/bombardier stalls).
                var measureBudget = options.StepDuration + TimeSpan.FromSeconds(45);
                var measured = await measureTask.WaitAsync(measureBudget, cancellationToken);
                windowClock.Stop();
                ProcessResourceSample? sampled = null;
                if (sampleTask != null)
                {
                    sampled = await sampleTask.WaitAsync(measureBudget, cancellationToken);
                }
                else if (handshakeWindow && sampledBefore is not null && samplePid is int afterPid)
                {
                    var elapsed = measureClock!.Elapsed;
                    sampled = ProcessResourceSampler.Capture(afterPid, sampleDescendants) is { } sampledAfter
                        ? ProcessResourceSampler.FromWindow(sampledBefore, sampledAfter, elapsed)
                        : null;
                }

                ProcessResourceSample? proxyOnlySampled = null;
                if (proxyOnlyTask != null)
                {
                    proxyOnlySampled = await proxyOnlyTask.WaitAsync(measureBudget, cancellationToken);
                }
                else if (handshakeWindow && separateProxyOnlySample && proxyOnlyBefore is not null
                         && ProcessResourceSampler.Capture(proxyOnlyPid!.Value, includeDescendants: true)
                             is { } proxyOnlyAfter)
                {
                    proxyOnlySampled = ProcessResourceSampler.FromWindow(proxyOnlyBefore, proxyOnlyAfter,
                        measureClock!.Elapsed);
                }
                else if (!separateProxyOnlySample)
                {
                    proxyOnlySampled = sampled;
                }

                var lsassSample = lsassBefore is { } lsassStart && lsass!.Capture() is { } lsassEnd
                    ? LsassCpuSampler.FromWindow(lsassStart, lsassEnd, lsassBaselineBusyCores)
                    : null;

                long? treeUniqueRssPeak = null;
                if (treeUniqueTask != null)
                {
                    treeUniqueRssPeak = await treeUniqueTask.WaitAsync(measureBudget, cancellationToken);
                }
                else if (handshakeWindow && treeUniqueSupported && treeUniquePid is int afterTuPid)
                {
                    treeUniqueRssPeak = ProcessResourceSampler.CaptureTreeUniqueRss(afterTuPid,
                        includeDescendants: true) ?? treeUniqueBefore;
                }

                return (measured, sampled, proxyOnlySampled, lsassSample, treeUniqueRssPeak);
            }

            foreach (var concurrency in options.ConcurrencySteps)
            {
                if (arm.RewriteDiscoveryMidRamp && !discoveryRewritten &&
                    options.ConcurrencySteps.Length > 0 &&
                    concurrency == options.ConcurrencySteps[options.ConcurrencySteps.Length / 2] &&
                    !string.IsNullOrWhiteSpace(stack.DiscoveryFilePath) &&
                    stack.OriginHttpPort is int originPort)
                {
                    TitaniumCliHost.RewriteDiscoveryFile(stack.DiscoveryFilePath!, originPort);
                    discoveryRewritten = true;
                    ProbeLog.Info($"  mid-ramp discovery rewrite → {stack.DiscoveryFilePath}");
                    await Task.Delay(300, cancellationToken);
                }

                ProbeLog.Info($"  warmup c={concurrency} for {options.Warmup.TotalSeconds:F0}s...");
                LoadResult result;
                ProcessResourceSample? resources = null;
                ProcessResourceSample? proxyOnlyResources = null;
                LsassCpuSample? lsassSample = null;
                long? treeUniqueRssPeak = null;
                ProcessResourceSample? clientResources = null;
                try
                {
                    if (useQuic)
                    {
                        var ep = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, quicPort!.Value);
                        // TWP TransparentQuic uses :authority as the upstream target. Managed reverse uses the listen host.
                        var authority = ResolveQuicAuthority(arm.Mode, stack);
                        await QuicHttp3LoadGenerator.WarmupAsync(ep, "localhost", authority,
                            concurrency, options.Warmup, cancellationToken, workload);
                    }
                    else if (useGrpc)
                    {
                        await GrpcLoadGenerator.WarmupAsync(targetUri, concurrency, options.Warmup,
                            cancellationToken);
                    }
                    else if (useBombardier)
                    {
                        await BombardierLoadGenerator.WarmupAsync(targetUri, concurrency, options.Warmup, workload,
                            cancellationToken);
                    }
                    else
                    {
                        await EmbeddedLoadGenerator.WarmupAsync(loadOptions, concurrency, options.Warmup, cancellationToken);
                    }

                        (result, resources, proxyOnlyResources, lsassSample, treeUniqueRssPeak) =
                            await MeasureOnceAsync(concurrency);
                    // Generators report 100% errors when the window completed nothing. That row
                    // would stop the ramp one step early and leave c=64 with no SLO pass, and the
                    // gate reads only c=64 - so an arm with no c=64 row fails the whole release
                    // ("missing data (partial pair in CSV)"). It is a wedged generator or a stalled
                    // QUIC handshake, not a throughput result, so retry before believing it.
                    for (var attempt = 1; attempt <= InconclusiveRetryLimit && result.Ok == 0; attempt++)
                    {
                        ProbeLog.Info(
                            $"  inconclusive window c={concurrency} (0 completed, {result.Errors} errors); re-measure {attempt}/{InconclusiveRetryLimit}");
                    (result, resources, proxyOnlyResources, lsassSample, treeUniqueRssPeak) =
                        await MeasureOnceAsync(concurrency);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // Lossy H3 / MsQuic can abort a step; record a hard fail and continue the ramp.
                    ProbeLog.Error($"  step c={concurrency} aborted: {ex.GetType().Name}: {ex.Message}");
                    result = new LoadResult(
                        Generator: generatorLabel,
                        Concurrency: concurrency,
                        DurationSeconds: options.StepDuration.TotalSeconds,
                        Ok: 0,
                        Errors: 1,
                        Rps: 0,
                        ErrorRatePercent: 100,
                        P50Ms: 0,
                        P99Ms: 0,
                        MaxMs: 0,
                        NegotiatedVersionHint: stack.RequestHttpVersion.ToString());
                }

                if (ClientGeneratorMismatch(expectedManagedClientTls, generatorLabel, result.Generator) is { } mismatch)
                    throw new GeneratorMismatchException(mismatch);

                if (clientProcessMetrics)
                {
                    clientResources = resources;
                    resources = null;
                    proxyOnlyResources = null;
                    treeUniqueRssPeak = null;
                }
                var proxyMemoryIncludesHost = proxyOnlyResources is null
                    ? (bool?)null
                    : proxyMemoryPlan.IncludesServeProxyHost;

                var meetsSlo = result.ErrorRatePercent < options.MaxErrorRatePercent && result.P99Ms <= p99Slo;
                // A window that completed nothing even after the retries is a stalled generator, not
                // a capacity result. Record the row (so the CSV shows what happened) but do not treat
                // it as the breaking point: doing so ends the ramp and leaves no c=64 row for the
                // gate, which reports the arm as missing and fails the release.
                var wedged = result.Ok == 0;
                if (wedged)
                {
                    ProbeLog.Info($"  c={concurrency} wedged (0 completed) after retries; continuing the ramp");
                }
                await CsvWriter.WriteRowAsync(csv, arm.Name, result, meetsSlo, nginxVersion, maxCached, workload,
                    stack.YarpVersion, resources, haproxyVersion, envoyVersion, lsassSample, clientResources,
                    proxyOnlyResources, proxyMemoryIncludesHost, pingoraVersion: stack.PingoraVersion,
                    proxyTreeUniqueRssPeakBytes: treeUniqueRssPeak);
                await csv.FlushAsync(cancellationToken);

                var resourceHint = "";
                if ((resources ?? clientResources) is { } r)
                {
                    resourceHint = r.AvgCpuPercent is { } pct
                        ? string.Create(CultureInfo.InvariantCulture,
                            $" memory_rss={r.PeakRssBytes} cpu_avg={pct:F1}%")
                        : string.Create(CultureInfo.InvariantCulture,
                            $" memory_rss={r.PeakRssBytes}");
                }
                if (lsassSample is { } ls)
                {
                    var proxyUs = resources?.AvgCpuPercent is { } pct && result.Rps > 0
                        ? pct / 100.0 * Environment.ProcessorCount / result.Rps * 1_000_000.0
                        : (double?)null;
                    var netLsassUs = result.Rps > 0
                        ? ls.NetBusyCores / result.Rps * 1_000_000.0
                        : (double?)null;
                    var sumUs = proxyUs is { } p && netLsassUs is { } n ? p + n : (double?)null;
                    resourceHint += string.Create(CultureInfo.InvariantCulture,
                        $" proxy_cpu_us={proxyUs:F2} net_lsass_cpu_us={netLsassUs:F2} sum_cpu_us={sumUs:F2}");
                }
                ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                    $"    rps={result.Rps:F0} err%={result.ErrorRatePercent:F3} p50={result.P50Ms:F1}ms p99={result.P99Ms:F1}ms max={result.MaxMs:F1}ms ver={result.NegotiatedVersionHint} slo={(meetsSlo ? "PASS" : "FAIL")}{resourceHint}"));

                if (peak == null || result.Rps > peak.Rps)
                {
                    peak = result;
                    peakResources = resources ?? clientResources;
                }

                if (meetsSlo)
                {
                    lastGood = result;
                    lastGoodConcurrency = concurrency;
                }
                else if (wedged)
                {
                    // Keep any earlier good step and keep ramping. Never stop on a wedged window:
                    // the gate needs a c=64 row to compute a ratio at all.
                    stopOnSloFailStepsRemaining = -1;
                }
                else if (lastGood != null)
                {
                    ProbeLog.Info($"    (breaking-point candidate at c={lastGoodConcurrency})");
                    if (options.StopOnSloFail && stopOnSloFailStepsRemaining < 0)
                    {
                        stopOnSloFailStepsRemaining = 1;
                        ProbeLog.Info("    (stop-on-slo-fail: one more step for peak confirmation)");
                    }
                }

                if (stopOnSloFailStepsRemaining == 0)
                {
                    ProbeLog.Info("    (stop-on-slo-fail: peak confirmation done; ending arm)");
                    break;
                }

                if (stopOnSloFailStepsRemaining > 0)
                    stopOnSloFailStepsRemaining--;
            }

            ProbeLog.Info(string.Create(CultureInfo.InvariantCulture,
                $"  summary arm={arm.Name} sustainable_rps={(lastGood?.Rps ?? 0):F0} @ c={lastGoodConcurrency} peak_rps={(peak?.Rps ?? 0):F0} @ c={peak?.Concurrency ?? 0} p99_slo_ms={p99Slo:F0}"));

            return new ArmPeakResult(peak?.Rps ?? 0, peakResources?.PeakRssBytes, peakResources?.AvgCpuPercent);
        }
        finally
        {
            scrapeCts.Cancel();
            if (scrapeTask != null)
            {
                try { await scrapeTask; }
                catch (OperationCanceledException) { /* expected */ }
            }

            if (tcpLink != null)
                await tcpLink.DisposeAsync();
            if (udpLink != null)
                await udpLink.DisposeAsync();
        }
    }

    private static async Task RunControlPlaneScrapeLoopAsync(string controlPlaneUrl, string sharedSecret,
        CancellationToken cancellationToken, string? dashboardUrl = null)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        http.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-Titanium-Control-Secret", sharedSecret);

        var baseUri = new Uri(controlPlaneUrl);
        var snapshotUrl = new Uri(baseUri, "/v1/snapshot").AbsoluteUri;
        string? metricsUrl = null;
        if (!string.IsNullOrWhiteSpace(dashboardUrl))
            metricsUrl = new Uri(new Uri(dashboardUrl), "/metrics").AbsoluteUri;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                _ = await http.GetAsync(snapshotUrl, cancellationToken);
                // When a dashboard URL is provided (PlusMetricsScrape), also scrape Prometheus
                // /metrics on the dashboard port. Snapshot-only otherwise.
                if (metricsUrl != null)
                    _ = await http.GetAsync(metricsUrl, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // best-effort scrape; do not fail the arm
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    ///     TWP <c>TransparentQuicProxyEndPoint</c> forwards using <c>:authority</c> as the upstream target
    ///     when an origin QUIC port is published. Managed reverse listens on the listen host directly.
    /// </summary>
    private static string ResolveQuicAuthority(ProbeMode mode, ChildProcessStack stack)
    {
        var yarpInboundH3 = mode is ProbeMode.YarpReverseHttp3Cleartext
            or ProbeMode.YarpReverseHttp3ToHttp2
            or ProbeMode.YarpReverseHttp3ToHttp3
            or ProbeMode.YarpReverseHttp3ToHttpsHttp1
            or ProbeMode.NginxReverseHttp3Cleartext or ProbeMode.NginxReverseHttp3ToHttpsHttp1
            or ProbeMode.HaproxyReverseHttp3Cleartext or ProbeMode.HaproxyReverseHttp3ToHttpsHttp1
            or ProbeMode.EnvoyReverseHttp3Cleartext or ProbeMode.EnvoyReverseHttp3ToHttpsHttp1
            || (PeerWire.TryGet(mode, out var wire) && wire.Inbound == PeerInboundProto.H3);
        if (yarpInboundH3)
            return "localhost";

        return stack.OriginQuicPort is { } originPort
            ? $"localhost:{originPort}"
            : "localhost";
    }

    /// <summary>
    ///     Publishable TWP÷peer ratios require the same load generator on both sides.
    ///     Throws when CSV/generator labels would mix quic-http3 with HttpClient for an H3 pair.
    /// </summary>
    internal static void EnsureMatchedGenerators(string twpGenerator, string yarpGenerator, string armLabel)
    {
        var a = NormalizeGenerator(twpGenerator);
        var b = NormalizeGenerator(yarpGenerator);
        if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Refusing TWP÷YARP ratio for '{armLabel}': generators differ ({a} vs {b}). Match clients first.");
        }
    }

    private static string NormalizeGenerator(string? generator) =>
        string.IsNullOrWhiteSpace(generator) ? "dotnet-httpclient" : generator.Trim();

    private static string ProbeNginxVersion(string exe)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-v",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            if (p == null) return "unknown";
            var err = p.StandardError.ReadToEnd();
            var stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            var text = string.IsNullOrWhiteSpace(err) ? stdout : err;
            return text.Trim().Replace('\n', ' ');
        }
        catch
        {
            return "unknown";
        }
    }

    private static string ProbeHaproxyVersion(string exe)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-v",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            if (p == null) return "unknown";
            var stdout = p.StandardOutput.ReadToEnd();
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            var text = string.IsNullOrWhiteSpace(stdout) ? err : stdout;
            return text.Trim().Replace('\n', ' ');
        }
        catch
        {
            return "unknown";
        }
    }

    private static string ProbeEnvoyVersion(string exe)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--version",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            if (p == null) return "unknown";
            var stdout = p.StandardOutput.ReadToEnd();
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            var text = string.IsNullOrWhiteSpace(stdout) ? err : stdout;
            return text.Trim().Replace('\n', ' ');
        }
        catch
        {
            return "unknown";
        }
    }
}
