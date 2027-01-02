using System.Net.Http;
using System.Text;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>gRPC streaming shape used by the compare-grpc arms.</summary>
internal enum GrpcCallMode
{
    /// <summary>One request, one response.</summary>
    Unary,

    /// <summary>One request, a eight-message server stream with trailers.</summary>
    ServerStream,

    /// <summary>Duplex stream: the client writes a message and reads the echo while the stream stays open.</summary>
    BidiStream
}

/// <summary>Opaque tunnel family for the compare-tunnels arms.</summary>
internal enum TunnelKind
{
    None,

    /// <summary>HTTP/1.1 <c>CONNECT host:port</c> tunnel to the opaque echo target.</summary>
    HttpConnect,

    /// <summary>SOCKS4 CONNECT to the opaque echo target.</summary>
    Socks4,

    /// <summary>SOCKS5 CONNECT to the opaque echo target.</summary>
    Socks5,

    /// <summary>MASQUE CONNECT-UDP (RFC 9298 capsules over H2) to the UDP echo target.</summary>
    MasqueConnectUdp
}

/// <summary>Load shape for the compare-scale arms.</summary>
internal enum ScaleShape
{
    None,

    /// <summary>2,048 idle connections open with 64 active request workers.</summary>
    MixedConnections,

    /// <summary>Random mid-POST resets, then a leak assertion on RSS and open descriptors.</summary>
    ClientAbortStorm,

    /// <summary><c>Expect: 100-continue</c> POST that waits for the interim response before the body.</summary>
    ExpectContinue
}

/// <summary>
/// Workload knobs for saturation arms. Defaults preserve the historical tiny-GET loopback matrix.
/// </summary>
internal sealed class WorkloadOptions
{
    public static readonly int TinyJsonBytes =
        Encoding.UTF8.GetByteCount(OriginServer.ResponseBody);

    public string Method { get; init; } = "GET";
    public int ResponseBytes { get; init; } = TinyJsonBytes;
    public int RequestBytes { get; init; }
    public bool KeepAlive { get; init; } = true;
    public int DelayMs { get; init; }
    public double LossPercent { get; init; }

    /// <summary>Extra <c>-lossy-streamcap8</c> arm only: cap advertised H2 streams at 8.</summary>
    public bool LossyH2StreamCap8 { get; init; }
    public bool CaptureTlsTiming { get; init; }
    public int ClientReadChunkBytes { get; init; }
    public int ClientReadSleepMs { get; init; }
    public int EarlyResponseAfterBytes { get; init; }
    public bool IsDuplexHttp { get; init; }
    public bool IsWebSocket { get; init; }

    /// <summary>
    /// RFC 8441 extended CONNECT WebSocket over HTTP/2 (compare-ws-h2). Implies <see cref="IsWebSocket"/>.
    /// </summary>
    public bool IsHttp2WebSocket { get; init; }

    /// <summary>Unary gRPC Echo over H2 TLS (compare-grpc arms).</summary>
    public bool IsGrpc { get; init; }

    /// <summary>Optional extra request headers (e.g. Authorization Bearer for JWT edition arm).</summary>
    public IReadOnlyDictionary<string, string>? ExtraHeaders { get; init; }

    /// <summary>Read a large response body as a stream instead of buffering the whole content.</summary>
    public bool IsBulkStream { get; init; }

    /// <summary>Origin answers <c>text/event-stream</c> with 64-256 B events every 5-10 ms.</summary>
    public bool IsServerSentEvents { get; init; }

    /// <summary>Realistic 4-8 KiB request and response header block.</summary>
    public bool IsLargeHeaders { get; init; }

    /// <summary>HTTP/1.0 request with <c>Connection: close</c>; the client reads to EOF.</summary>
    public bool IsHttp10Close { get; init; }

    /// <summary>Force TLS 1.2 on both legs (compare-tls-cost <c>h1tls12-*</c> rows).</summary>
    public bool IsTls12 { get; init; }

    /// <summary>New connection per request with the TLS session cache left enabled (PSK resumption attempt).</summary>
    public bool IsTlsResume { get; init; }

    /// <summary>Send <c>Expect: 100-continue</c> and wait for the interim response before the body.</summary>
    public bool IsExpectContinue { get; init; }

    /// <summary>Present the probe CA's client certificate on the client leg (mTLS arm).</summary>
    public bool IsMutualTls { get; init; }

    public GrpcCallMode GrpcMode { get; init; } = GrpcCallMode.Unary;

    public TunnelKind TunnelKind { get; init; }

    public ScaleShape ScaleShape { get; init; }

    /// <summary>Idle connections held open by <see cref="ScaleShape.MixedConnections"/>.</summary>
    public int ScaleIdleConnections { get; init; }

    /// <summary>Active request workers for <see cref="ScaleShape.MixedConnections"/>.</summary>
    public int ScaleActiveWorkers { get; init; }

    public bool IsLossy => DelayMs > 0 || LossPercent > 0;
    public bool IsHeavyBody => ResponseBytes > TinyJsonBytes || RequestBytes > 0;
    public bool IsHandshake => !KeepAlive;
    public bool IsSlowConsumer => ClientReadChunkBytes > 0 && ClientReadSleepMs > 0;
    public bool IsEarlyResponse => EarlyResponseAfterBytes > 0;
    public bool IsTunnel => TunnelKind != TunnelKind.None;
    public bool IsScale => ScaleShape != ScaleShape.None;
    public bool IsStreaming => IsBulkStream || IsServerSentEvents;

    public bool IsArchitectureSensitive =>
        IsSlowConsumer || IsEarlyResponse || IsDuplexHttp || IsWebSocket || IsHttp2WebSocket;

    public HttpMethod HttpMethod =>
        string.Equals(Method, "POST", StringComparison.OrdinalIgnoreCase)
            ? HttpMethod.Post
            : HttpMethod.Get;

    public static WorkloadOptions TinyGet { get; } = new();

    public static WorkloadOptions ForBodyGet(int responseBytes) => new()
    {
        Method = "GET",
        ResponseBytes = responseBytes,
        KeepAlive = true,
        IsBulkStream = responseBytes >= 1024 * 1024
    };

    public static WorkloadOptions ForPost(int requestBytes, int responseBytes) => new()
    {
        Method = "POST",
        RequestBytes = requestBytes,
        ResponseBytes = responseBytes,
        KeepAlive = true
    };

    public static WorkloadOptions ForLossy(int responseBytes, int delayMs, double lossPercent,
        bool streamCap8 = false) => new()
    {
        Method = "GET",
        ResponseBytes = responseBytes,
        KeepAlive = true,
        DelayMs = delayMs,
        LossPercent = lossPercent,
        LossyH2StreamCap8 = streamCap8
    };

    public static WorkloadOptions ForTlsKeepAlive(int responseBytes) => new()
    {
        Method = "GET",
        ResponseBytes = responseBytes,
        KeepAlive = true,
        CaptureTlsTiming = false
    };

    public static WorkloadOptions ForTlsNewConnection() => new()
    {
        Method = "GET",
        ResponseBytes = TinyJsonBytes,
        KeepAlive = false,
        // RPS fairness: do not enable TWP-only timing capture on the NC arm (YARP has no equivalent).
        // Set TWP_RPS_CAPTURE_TLS=1 manually when collecting ClientTlsTiming.
        CaptureTlsTiming = false
    };

    /// <summary>New connection per request with the TLS session cache on, so a resumption can land.</summary>
    public static WorkloadOptions ForTlsResume() => new()
    {
        Method = "GET",
        ResponseBytes = TinyJsonBytes,
        KeepAlive = false,
        IsTlsResume = true
    };

    public static WorkloadOptions ForSlowConsumer() => new()
    {
        Method = "GET",
        ResponseBytes = 256 * 1024,
        KeepAlive = true,
        ClientReadChunkBytes = 16 * 1024,
        ClientReadSleepMs = 8
    };

    public static WorkloadOptions ForEarlyResponse() => new()
    {
        Method = "POST",
        RequestBytes = 64 * 1024,
        ResponseBytes = 64 * 1024,
        KeepAlive = true,
        EarlyResponseAfterBytes = 8 * 1024
    };

    public static WorkloadOptions ForDuplexH2() => new()
    {
        Method = "POST",
        RequestBytes = 64 * 1024,
        ResponseBytes = 64 * 1024,
        KeepAlive = true,
        EarlyResponseAfterBytes = 8 * 1024,
        IsDuplexHttp = true
    };

    public static WorkloadOptions ForWebSocket() => new()
    {
        Method = "GET",
        KeepAlive = true,
        IsWebSocket = true
    };

    /// <summary>RFC 8441 extended CONNECT WebSocket over H2 TLS → H1 plain origin.</summary>
    public static WorkloadOptions ForHttp2WebSocket() => new()
    {
        Method = "GET",
        KeepAlive = true,
        IsWebSocket = true,
        IsHttp2WebSocket = true
    };

    public static WorkloadOptions ForGrpc() => new()
    {
        Method = "GET",
        KeepAlive = true,
        IsGrpc = true
    };

    /// <summary>Server-streaming gRPC: one request, eight 64 KiB messages plus trailers.</summary>
    public static WorkloadOptions ForGrpcServerStream() => new()
    {
        Method = "GET",
        KeepAlive = true,
        IsGrpc = true,
        GrpcMode = GrpcCallMode.ServerStream
    };

    /// <summary>Bidirectional streaming gRPC: 64 KiB message in, echo out, stream stays open.</summary>
    public static WorkloadOptions ForGrpcBidiStream() => new()
    {
        Method = "GET",
        KeepAlive = true,
        IsGrpc = true,
        GrpcMode = GrpcCallMode.BidiStream
    };

    /// <summary>4 MiB response read as a stream (compare-bulk download row).</summary>
    public static WorkloadOptions ForBulkDownload(int responseBytes) => new()
    {
        Method = "GET",
        ResponseBytes = responseBytes,
        KeepAlive = true,
        IsBulkStream = true
    };

    /// <summary>4 MiB request body with a tiny response (compare-bulk upload row).</summary>
    public static WorkloadOptions ForBulkUpload(int requestBytes) => new()
    {
        Method = "POST",
        RequestBytes = requestBytes,
        ResponseBytes = TinyJsonBytes,
        KeepAlive = true,
        IsBulkStream = true
    };

    /// <summary>Server-sent events: 8 events of 128 B, 8 ms apart.</summary>
    public static WorkloadOptions ForServerSentEvents() => new()
    {
        Method = "GET",
        ResponseBytes = 128,
        KeepAlive = true,
        IsServerSentEvents = true
    };

    /// <summary>4 KiB request header plus a 4 KiB response header.</summary>
    public static WorkloadOptions ForLargeHeaders() => new()
    {
        Method = "GET",
        ResponseBytes = TinyJsonBytes,
        KeepAlive = true,
        IsLargeHeaders = true,
        ExtraHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-rps-blob"] = OriginServer.LargeHeaderValue
        }
    };

    /// <summary>HTTP/1.0 GET with <c>Connection: close</c>.</summary>
    public static WorkloadOptions ForHttp10Close() => new()
    {
        Method = "GET",
        ResponseBytes = TinyJsonBytes,
        KeepAlive = false,
        IsHttp10Close = true
    };

    /// <summary>TLS 1.2 keep-alive tiny GET.</summary>
    public static WorkloadOptions ForTls12KeepAlive() => new()
    {
        Method = "GET",
        ResponseBytes = TinyJsonBytes,
        KeepAlive = true,
        IsTls12 = true
    };

    /// <summary>TLS 1.2 new-connection tiny GET.</summary>
    public static WorkloadOptions ForTls12NewConnection() => new()
    {
        Method = "GET",
        ResponseBytes = TinyJsonBytes,
        KeepAlive = false,
        IsTls12 = true
    };

    /// <summary>mTLS: TLS client leg that presents the probe CA's client certificate.</summary>
    public static WorkloadOptions ForMutualTls() => new()
    {
        Method = "GET",
        ResponseBytes = TinyJsonBytes,
        KeepAlive = true,
        IsMutualTls = true
    };

    /// <summary>Opaque tunnel: one echo round-trip per sample.</summary>
    public static WorkloadOptions ForTunnel(TunnelKind kind) => new()
    {
        Method = "GET",
        KeepAlive = true,
        TunnelKind = kind
    };

    /// <summary>2,048 idle connections with 64 active workers.</summary>
    public static WorkloadOptions ForScaleMixed(int idleConnections, int activeWorkers) => new()
    {
        Method = "GET",
        ResponseBytes = TinyJsonBytes,
        KeepAlive = true,
        ScaleShape = ScaleShape.MixedConnections,
        ScaleIdleConnections = idleConnections,
        ScaleActiveWorkers = activeWorkers
    };

    /// <summary>Random mid-POST resets with a leak assertion.</summary>
    public static WorkloadOptions ForClientAbortStorm() => new()
    {
        Method = "POST",
        RequestBytes = 256 * 1024,
        ResponseBytes = 64 * 1024,
        KeepAlive = true,
        ScaleShape = ScaleShape.ClientAbortStorm
    };

    /// <summary><c>Expect: 100-continue</c> POST.</summary>
    public static WorkloadOptions ForExpectContinue() => new()
    {
        Method = "POST",
        RequestBytes = 64 * 1024,
        ResponseBytes = TinyJsonBytes,
        KeepAlive = true,
        IsExpectContinue = true,
        ScaleShape = ScaleShape.ExpectContinue
    };

    public WorkloadOptions WithCaptureTlsTiming(bool capture) => Copy(captureTlsTiming: capture);

    public WorkloadOptions WithExtraHeaders(IReadOnlyDictionary<string, string>? headers) =>
        Copy(extraHeaders: headers, replaceExtraHeaders: true);

    public WorkloadOptions Copy(
        string? method = null,
        int? responseBytes = null,
        int? requestBytes = null,
        bool? keepAlive = null,
        int? delayMs = null,
        double? lossPercent = null,
        bool? lossyH2StreamCap8 = null,
        bool? captureTlsTiming = null,
        int? clientReadChunkBytes = null,
        int? clientReadSleepMs = null,
        int? earlyResponseAfterBytes = null,
        bool? isDuplexHttp = null,
        bool? isWebSocket = null,
        bool? isHttp2WebSocket = null,
        bool? isGrpc = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        bool replaceExtraHeaders = false,
        bool? isBulkStream = null,
        bool? isServerSentEvents = null,
        bool? isLargeHeaders = null,
        bool? isHttp10Close = null,
        bool? isTls12 = null,
        bool? isTlsResume = null,
        bool? isExpectContinue = null,
        GrpcCallMode? grpcMode = null) => new()
    {
        Method = method ?? Method,
        ResponseBytes = responseBytes ?? ResponseBytes,
        RequestBytes = requestBytes ?? RequestBytes,
        KeepAlive = keepAlive ?? KeepAlive,
        DelayMs = delayMs ?? DelayMs,
        LossPercent = lossPercent ?? LossPercent,
        LossyH2StreamCap8 = lossyH2StreamCap8 ?? LossyH2StreamCap8,
        CaptureTlsTiming = captureTlsTiming ?? CaptureTlsTiming,
        ClientReadChunkBytes = clientReadChunkBytes ?? ClientReadChunkBytes,
        ClientReadSleepMs = clientReadSleepMs ?? ClientReadSleepMs,
        EarlyResponseAfterBytes = earlyResponseAfterBytes ?? EarlyResponseAfterBytes,
        IsDuplexHttp = isDuplexHttp ?? IsDuplexHttp,
        IsWebSocket = isWebSocket ?? IsWebSocket,
        IsHttp2WebSocket = isHttp2WebSocket ?? IsHttp2WebSocket,
        IsGrpc = isGrpc ?? IsGrpc,
        ExtraHeaders = replaceExtraHeaders ? extraHeaders : (extraHeaders ?? ExtraHeaders),
        IsBulkStream = isBulkStream ?? IsBulkStream,
        IsServerSentEvents = isServerSentEvents ?? IsServerSentEvents,
        IsLargeHeaders = isLargeHeaders ?? IsLargeHeaders,
        IsHttp10Close = isHttp10Close ?? IsHttp10Close,
        IsTls12 = isTls12 ?? IsTls12,
        IsTlsResume = isTlsResume ?? IsTlsResume,
        IsExpectContinue = isExpectContinue ?? IsExpectContinue,
        GrpcMode = grpcMode ?? GrpcMode,
        IsMutualTls = IsMutualTls,
        TunnelKind = TunnelKind,
        ScaleShape = ScaleShape,
        ScaleIdleConnections = ScaleIdleConnections,
        ScaleActiveWorkers = ScaleActiveWorkers
    };

    public double ResolveP99SloMs(double http1, double http2, double http3, double httpsMitm,
        ProbeMode mode)
    {
        if (IsArchitectureSensitive)
            return 5000;
        if (IsLossy)
            return 2000;
        // A 4 MiB body, an SSE stream, a held-open tunnel, and the 2,048-connection scale shape are
        // latency-bound by design; a tight SLO would end the ramp before its measure step.
        if (IsStreaming || IsTunnel || IsScale)
            return 10000;
        if (IsHandshake)
        {
            // Win/Linux .NET clears 200 ms at c=64 (p99 ~90–110). macOS-15-intel SslStream
            // new-connection TLS sits ~70 RPS with c=8 p99 often 200–400 ms for both TWP and
            // YARP (nginx/HAProxy still pass 200). Same peer SLO on Mac — do not loosen Win/Linux.
            if (OperatingSystem.IsMacOS())
                return 500;
            return 200;
        }
        if (IsHeavyBody)
            return 500;

        return mode switch
        {
            ProbeMode.HttpsMitm or ProbeMode.ReverseHttp1Mitm
                or ProbeMode.ExplicitHttp1Multi or ProbeMode.ExplicitHttp2Multi =>
                httpsMitm,
            _ when PeerWire.TryGet(mode, out var wire) &&
                   wire.Inbound is PeerInboundProto.H2c or PeerInboundProto.H2Tls =>
                http2,
            _ when PeerWire.TryGet(mode, out var h3Wire) && h3Wire.Inbound == PeerInboundProto.H3 =>
                http3,
            ProbeMode.ReverseHttp2 or ProbeMode.ReverseHttp2Cleartext or ProbeMode.ReverseHttp2ToH2c
                or ProbeMode.YarpReverseHttp2 or ProbeMode.YarpReverseHttp2ToH2c
                or ProbeMode.YarpReverseHttp2ToHttps or ProbeMode.YarpReverseHttp2ToHttpsHttp1
                or ProbeMode.ReverseH2c or ProbeMode.ReverseH2cToH2c or ProbeMode.ReverseH2cToH1
                or ProbeMode.ReverseH2cToHttps or ProbeMode.YarpReverseH2cToHttps
                or ProbeMode.YarpReverseH2c or ProbeMode.YarpReverseH2cToH2c or ProbeMode.YarpReverseH2cToH1
                or ProbeMode.NginxReverseHttp2 or ProbeMode.NginxReverseHttp2ToHttpsHttp1
                or ProbeMode.HaproxyReverseHttp2 or ProbeMode.HaproxyReverseHttp2ToHttpsHttp1
                or ProbeMode.EnvoyReverseHttp2 or ProbeMode.EnvoyReverseHttp2ToHttpsHttp1
                or ProbeMode.ReverseHttp2ToHttp3 or ProbeMode.YarpReverseHttp2ToHttp3
                or ProbeMode.ReverseH2cToH3 or ProbeMode.YarpReverseH2cToH3
                or ProbeMode.MitmHttp2ToHttp1
                or ProbeMode.TwpCliReverseHttp2
                or ProbeMode.ConnectTunnel or ProbeMode.TwpCliConnectTunnel
                or ProbeMode.MasqueConnectUdp or ProbeMode.TwpCliMasqueConnectUdp =>
                http2,
            ProbeMode.ReverseHttp3 or ProbeMode.ReverseHttp3Cleartext or ProbeMode.YarpReverseHttp3Cleartext
                or ProbeMode.NginxReverseHttp3Cleartext or ProbeMode.NginxReverseHttp3ToHttpsHttp1
                or ProbeMode.HaproxyReverseHttp3Cleartext or ProbeMode.HaproxyReverseHttp3ToHttpsHttp1
                or ProbeMode.EnvoyReverseHttp3Cleartext or ProbeMode.EnvoyReverseHttp3ToHttpsHttp1
                or ProbeMode.ReverseHttp3ToHttp2 or ProbeMode.YarpReverseHttp3ToHttp2
                or ProbeMode.ReverseHttp3ToH2c or ProbeMode.YarpReverseHttp3ToH2c
                or ProbeMode.YarpReverseHttp3ToHttp3 or ProbeMode.YarpReverseHttp3ToHttpsHttp1
                or ProbeMode.ReverseHttp1ToHttp3 or ProbeMode.YarpReverseHttp1ToHttp3
                or ProbeMode.ReverseHttp1PlainToHttp3 or ProbeMode.YarpReverseHttp1PlainToHttp3
                or ProbeMode.MitmHttp3ToHttp1 or ProbeMode.TwpCliReverseHttp3Cleartext =>
                http3,
            _ => http1
        };
    }

    public string Suffix
    {
        get
        {
            var suffix =
                $"{Method.ToLowerInvariant()}-r{ResponseBytes}-q{RequestBytes}-{(KeepAlive ? "ka" : "nc")}";
            if (IsLossy)
                suffix += $"-d{DelayMs}-l{LossPercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}";
            if (IsSlowConsumer)
                suffix += $"-slow{ClientReadChunkBytes}-{ClientReadSleepMs}";
            if (IsEarlyResponse)
                suffix += $"-early{EarlyResponseAfterBytes}";
            if (IsDuplexHttp)
                suffix += "-duplex";
            if (IsHttp2WebSocket)
                suffix += "-ws-h2";
            else if (IsWebSocket)
                suffix += "-ws";
            if (IsGrpc)
                suffix += GrpcMode switch
                {
                    GrpcCallMode.ServerStream => "-grpc-server-stream",
                    GrpcCallMode.BidiStream => "-grpc-bidi-stream",
                    _ => "-grpc"
                };
            if (IsBulkStream)
                suffix += "-bulk";
            if (IsServerSentEvents)
                suffix += "-sse";
            if (IsLargeHeaders)
                suffix += "-hdr";
            if (IsHttp10Close)
                suffix += "-h10";
            if (IsTls12)
                suffix += "-tls12";
            if (IsTlsResume)
                suffix += "-resume";
            if (IsExpectContinue)
                suffix += "-expect100";
            if (IsMutualTls)
                suffix += "-mtls";
            if (TunnelKind != TunnelKind.None)
                suffix += "-tunnel";
            suffix += ScaleShape switch
            {
                ScaleShape.MixedConnections => "-c2048-mixed",
                ScaleShape.ClientAbortStorm => "-abort-storm",
                ScaleShape.ExpectContinue => "-expect100",
                _ => string.Empty
            };
            return suffix;
        }
    }
}
