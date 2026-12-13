> For operators and .NET library users evaluating what Titanium can speak end-to-end.

A feature-by-feature snapshot of what Titanium Web Proxy actually implements for HTTP/1.0, HTTP/1.1,
HTTP/2, and HTTP/3, so you can tell at a glance whether something you depend on is fully supported,
relayed best-effort, or not implemented yet. "Yes" means the proxy actively parses/enforces the feature
(and you can observe/modify it via the public API where relevant); "Partial" means it works for the common
case but has a known gap; "No" means it isn't implemented; "N/A" means the concept does not apply to that
protocol version.

This table reflects the `develop` branch as of the HTTP/1.x and HTTP/2 gap-closure work (chunked trailers,
interim 1xx responses, and TLS body-write-hook parity for HTTP/1.x; HPACK dynamic-table correctness/reuse,
HEADERS/CONTINUATION reassembly and re-splitting, trailers, interim 1xx responses, two-hop flow control,
SETTINGS/PING/GOAWAY handling, and synthetic-response API parity for HTTP/2), plus the subsequent protocol
policy and safety hardening work (HTTP/2 frame/header-list bounds, bounded body streaming, RFC 8441 WebSocket
over HTTP/2 including the h2-client-to-h1-origin bridge, the native h2↔h2 tunnel, and the h1-client-to-h2-origin
bridge, WebSocket frame validation, Via header injection, multipart streaming, stacked Content-Encoding parsing,
and authentication retry
bounds), and HTTP/3 (QUIC) — including the six HTTP/3 gap-closure features: request-lifecycle
timing, 1xx interim response relay, per-chunk streaming body hooks (`OnRequestBodyWrite`/`OnResponseBodyWrite`),
upstream proxy chaining with TCP fallback, HTTPS/SVCB DNS discovery, and QPACK dynamic table (opt-in via
`ProxyServer.EnableQpackDynamicTable`). HTTP/2 has gone through a full regression pass and is now **on by
default** (`ProxyServer.EnableHttp2 = true`); set it to `false` to force HTTP/1.1 only. The library property
`ProxyServer.EnableHttp3` defaults to off. CLI and Inspector call `TryEnableHttp3IfSupported`, so HTTP/3
toward origin servers is on when `QuicListener.IsSupported` is true. Explicit HTTP/3 on the proxy listener
stays off unless that listener opts in (`ExplicitProxyEndPoint.EnableHttp3` or `type: explicit` with
`enableHttp3`). If you find something inaccurate,
please open an issue.

## Protocol bridges

The proxy can keep the client and origin on the same HTTP version, or translate between versions when
`UpstreamHttpProtocol` and (for TCP HTTP/1.1 ↔ HTTP/2) `AllowHttpProtocolTranslation` require it.
HTTP/1.0 is not a separate bridge: `OriginHttpVersionPolicy` only changes the request-line version on a
TCP HTTP/1 origin.

| Client | Origin | Kind | How |
|--------|--------|------|-----|
| HTTP/1.x | HTTP/1.x | Native | Default TCP pipeline. |
| HTTP/2 | HTTP/2 | Native or per-stream dispatch | TLS ALPN MITM (`EnableHttp2`, on by default). Prior-knowledge cleartext h2c on transparent reverse (`DecryptSsl: false`) for inbound clients; with `ForwardCleartext` + `UpstreamHttpProtocol.Http2`, origin is outbound h2c. When `ReverseProxyFastPath.RequiresPerRequestDispatch` is true, `SendHttp2ToHttp2DispatchBridge` leases one pooled `Http2OriginConnection` per client stream instead of a single native H2↔H2 relay. Forward-host-equivalent route tables keep the native relay. |
| HTTP/3 | HTTP/3 | Native | `QuicConnectionPool` + QPACK when `EnableHttp3` is on. A failed QUIC exchange is not retried on another transport, except in Auto mode where a silent origin gets one TCP replay of a safe bodiless request; forced HTTP/3 never falls back. See [HTTP/3](HTTP-3#user-content-when-an-http3-origin-is-slow-or-unreachable). |
| HTTP/1.1 | HTTP/2 | Bridge | `Http11ToHttp2BridgeHandler` when `UpstreamHttpProtocol.Http2` and `AllowHttpProtocolTranslation` are set (TLS ALPN `h2`, or cleartext h2c when `ForwardCleartext`). |
| HTTP/2 | HTTP/1.1 | Bridge | `Http2ToHttp11BridgeHandler` when `UpstreamHttpProtocol.Http11` and `AllowHttpProtocolTranslation` are set (TLS ALPN or inbound h2c client). |
| HTTP/1.1 | HTTP/3 | Bridge | `Http3OriginBridge.ForwardAsync` when H3 is selected. |
| HTTP/2 | HTTP/3 | Bridge | Cold CONNECT-time `SendHttp2ToHttp3Bridge` + `Http3OriginBridge.ForwardAsync` when H3 is selected (TLS ALPN or inbound h2c client). Mid-connection Alt-Svc upgrades on an existing H2↔H2 MITM relay are not taken. QUIC origins follow the same fallback rules as HTTP/3 → HTTP/3 above. |
| HTTP/3 | HTTP/2 | Bridge | `Http3OriginBridge.ForwardOverHttp2Async` via `Http2OriginConnection` (TLS ALPN `h2`, or cleartext h2c when `ForwardCleartext`) when `UpstreamHttpProtocol.Http2` is set. |
| HTTP/3 | HTTP/1.1 | Bridge | `TcpConnectionFactory` with default ALPN negotiation. A retryable gateway status on a bodiless request can replay onto another destination when the route sets `retry.attempts` (see [Gateway status retry](#user-content-gateway-status-retry)). An HTTP/3 client talking to an HTTP/2 origin is not retried. |

Not supported:

- `Upgrade: h2c` (prior-knowledge only). Explicit-proxy inbound h2c is not implemented.
- Mid-connection HTTP/2 → HTTP/3 on an already-open H2↔H2 MITM session.

WebSocket over HTTP/3 (RFC 9220) is supported when `EnableRfc8441 = true` (same switch as
RFC 8441). The proxy advertises `SETTINGS_ENABLE_CONNECT_PROTOCOL` on HTTP/3 and bridges
extended CONNECT (`:protocol = websocket`) to HTTP/1.1, HTTP/2, and HTTP/3 origins
(HTTP/1.1 upgrade, or native extended CONNECT when the origin advertises the setting;
otherwise HTTP/1.1 fallback).

WebSocket over HTTP/2 (`EnableRfc8441`) reuses the HTTP/1.1 ↔ HTTP/2 bridges (plus a native h2↔h2 DATA
tunnel). See [RFC 8441](#user-content-http2-safety-and-frame-validation) below. QUIC endpoint setup is on
[HTTP/3](HTTP-3).

## Observing the two legs

On a bridge, `Request.HttpVersion` and `Response.HttpVersion` are rewritten for the wire they are about to
cross: an HTTP/2 client bridged onto an HTTP/1.1 origin has its request rewritten to `1.1` before it is sent,
and an HTTP/1.1 client bridged onto an HTTP/2 or HTTP/3 origin has the response stamped with the client's
version so the client-side status line is valid. Those fields drive framing, so they stay as they are.

To label or branch on what each side actually negotiated, read the two read-only properties on
`e.HttpClient` instead:

| Property | Meaning |
|----------|---------|
| `ClientHttpVersion` | What the client negotiated with the proxy. |
| `OriginHttpVersion` | What the proxy spoke to the origin. `0.0` until a response exists. |

| Exchange | `ClientHttpVersion` | `OriginHttpVersion` |
|----------|---------------------|---------------------|
| HTTP/1.1 client to HTTP/1.1 origin (native) | 1.1 | 1.1 |
| HTTP/2 client to HTTP/2 origin (native) | 2.0 | 2.0 |
| HTTP/2 client to HTTP/1.1 origin (bridge) | 2.0 | 1.1 |
| HTTP/1.1 client to HTTP/2 origin (bridge) | 1.1 | 2.0 |
| HTTP/1.1 client to HTTP/3 origin (bridge) | 1.1 | 3.0 |
| HTTP/2 client to HTTP/3 origin (bridge) | 2.0 | 3.0 |

On a native exchange both properties return the raw `Request`/`Response` version, and reading
`OriginHttpVersion` never creates a response. The values hold for the whole exchange, including
`BeforeResponse` and `AfterResponse`, and are cleared when the connection is reused for the next request.
Titanium Inspector's Protocol column and its throttle latency decision use them.

## Gateway status retry

A route (or its cluster) opts in with `retry.attempts` greater than 0. Before the client has been sent a
byte, a retryable answer from the origin is replayed onto another destination, up to `attempts` times. The
client sees the last answer. Each replay picks a destination that has not been tried for this request.

| Option | Default | Effect |
|--------|---------|--------|
| `attempts` | 0 (off) | Replays per request. A cluster needs at least that many other usable destinations. |
| `statusCodes` | 502, 503, 504 | Statuses that trigger a replay. Accepts 429 and 500-599. |
| `perTryTimeoutMilliseconds` | 0 (off) | Response-header deadline for every try but the last. A try that runs out counts as a 504. The last try uses the route's own deadline. Needs a cluster with more than one destination. |
| `backoffMilliseconds` | 0 (none) | Wait before replay n of `backoff * 2^n`, capped at `maxBackoffMilliseconds`, plus jitter. |
| `maxBackoffMilliseconds` | 1000 | Cap for backoff and for a honored `Retry-After`. |
| `jitterPercent` | 20 | Random extra wait, 0 to this percent of the backoff. |
| `honorRetryAfter` | false | Use a delta-seconds `Retry-After` from the origin instead of the backoff, capped at `maxBackoffMilliseconds`. An HTTP-date is ignored. |
| `budgetPercent` | 0 (unlimited) | Replays in flight for a cluster may not exceed this percent of its in-flight requests. |
| `budgetMinConcurrent` | 3 | Floor for the budget, so a quiet cluster can still retry. A replay over the limit is refused and counted as `twp.proxy.status.retries_refused` with `reason=budget`. |
| `retryNonIdempotent` | false | Also replay POST and PATCH. Never retried otherwise. |
| `maxBufferedBodyBytes` | 65,536 | Largest buffered body that may be sent again. |

The wait before a replay is cancelled with the client request. `twp.proxy.status.retries` carries a `reason`
tag: `status` for an answer, `timeout` for a per-try deadline.

An HTTP/1.1 origin gets headers only, so a request with a body is never replayed to it. An HTTP/2 origin
replays a request whose HEADERS frame ended the stream, or whose body was fully buffered within
`maxBufferedBodyBytes` (for example read by a `BeforeRequest` handler). A body that is streaming to the
origin cannot be sent again.

| Path | Retried |
|------|---------|
| HTTP/1.1 client to an HTTP/1.1 origin | Yes |
| HTTP/2 client to an HTTP/1.1 origin | Yes |
| HTTP/3 client to an HTTP/1.1 origin | Yes |
| HTTP/3 client to an HTTP/2 origin | No |
| QUIC origins (HTTP/3 to HTTP/3, and HTTP/2 to HTTP/3) | No |
| HTTP/2 to HTTP/2 native relay | No |
| HTTP/2 to HTTP/2 per-stream dispatch bridge | Yes |
| HTTP/1.1 client to an HTTP/2 origin | Yes |
| CONNECT, WebSocket, a streamed request body, `Expect: 100-continue`, Windows authentication | Never |

## Connections and framing

| Feature | HTTP/1.0 | HTTP/1.1 | HTTP/2 | HTTP/3 | Notes |
|---|---|---|---|---|---|
| Persistent connections / keep-alive | Yes | Yes | Yes (inherent) | Yes (inherent) | `Connection: keep-alive` (1.0) / default (1.1); HTTP/2 multiplexes over one connection; HTTP/3 QUIC connections persist across streams. |
| Chunked transfer-encoding | N/A (no chunked in 1.0) | Yes | N/A (HTTP/2 uses DATA frames, not chunking) | N/A (HTTP/3 uses DATA frames) | Read and write, both request and response, via `HttpStream`. |
| Chunked trailers (trailing headers) | N/A | Yes | Yes | Yes | See `RequestResponseBase.TrailingHeaders`; forwarded/emitted for HTTP/1.x. For HTTP/2, a second HEADERS block without request/status pseudo-headers is decoded as trailers. For HTTP/3, trailing HEADERS after DATA are decoded into `TrailingHeaders` and emitted as a second HEADERS frame to the client (so gRPC `grpc-status` / `grpc-message` reach the client). |
| `Expect: 100-continue` | Yes | Yes | N/A (no equivalent frame flow) | N/A | `ProxyServer.Enable100ContinueBehaviour`. Set `CompatibilityMode100Continue = true` to emit a synthetic `100 Continue` to clients that block on it when `Enable100ContinueBehaviour = false`. |
| Other 1xx interim responses (e.g. 103 Early Hints) | N/A | Yes | Yes | Yes | Relayed for all protocol versions. HTTP/3: `Http3OriginBridge` loops on 1xx responses from the origin (up to 20 per request) and forwards each interim HEADERS frame to the client before the final response. |
| HEADERS/CONTINUATION reassembly and re-splitting | N/A | N/A | Yes | N/A | HTTP/3 uses QPACK (no CONTINUATION frames); multi-frame header blocks do not exist in HTTP/3. |
| `Upgrade` / WebSocket (101 Switching Protocols) | N/A | Yes | N/A | RFC 9220 | HTTP/3 uses extended CONNECT for WebSocket when `EnableRfc8441 = true`; HTTP/1.1, HTTP/2, and HTTP/3 origins. |
| `CONNECT` tunneling | Yes | Yes | Yes (via `ExplicitProxyEndPoint`) | Yes | Explicit HTTP/3 (`ExplicitProxyEndPoint.EnableHttp3`, default false, or UDP-only `ExplicitQuicProxyEndPoint`) tunnels classic `CONNECT` in HTTP/3 DATA frames. MITM when `DecryptSsl` is true; opaque TCP when it is false or `BeforeTunnelConnectRequest` excludes the host. The outer handshake uses the proxy identity certificate (`GenericCertificate` / `GenericCertificateName`). See [HTTP/3](HTTP-3#user-content-explicit-http3-proxy). |
| CONNECT-UDP (MASQUE, RFC 9298) | No | Opt-in `Upgrade: connect-udp` when `allowHttp11Upgrade` is true | Capsules on a `type: masque` listener, or on any listener with `acceptConnectUdp` | QUIC DATAGRAM when negotiated; otherwise capsules | With `UseManagedQuicStack` and `DecryptSsl` (and not excluded or overridden in `BeforeTunnelConnectRequest`), inner QUIC is terminated via `ManagedQuicListener.CreateInjected` and HTTP/3 requests run `BeforeRequest` / `BeforeResponse` through `Http3OriginBridge`. Otherwise the relay is opaque UDP and mints no certificate. On HTTP/3, both peers must negotiate RFC 9221 `max_datagram_frame_size` and RFC 9297 `SETTINGS_H3_DATAGRAM` (`0x33`) for QUIC DATAGRAM frames (quarter stream ID, context ID 0); otherwise capsules stay on the request stream. Without `acceptConnectUdp`, other listener types return 501. See [MASQUE](MASQUE). |
| connect-tcp | No | No | Opt-in on the listener (`acceptConnectTcp`, or `server.enableConnectTcp` for explicit listeners only) | Yes when advertised | HTTP/3 explicit listeners accept `:protocol = connect-tcp` in HTTP/3 DATA frames when that token is advertised, with the same decrypt or opaque rule as classic `CONNECT`. HTTP/2 to HTTP/2 forwards `:protocol=connect-tcp`. HTTP/2 to a TCP origin opens that authority (or HTTP CONNECT through an upstream proxy) and does not send a WebSocket upgrade. Reverse listeners do not advertise extended CONNECT unless they opt in. |
| WebTransport (HTTP/1.1 and HTTP/2 capsules) | No | Opt-in `Upgrade: webtransport` | Opt-in `:protocol=webtransport` | 501 | See [WebTransport](WebTransport). HTTP/3 needs datagrams. |
| ALPN-based protocol routing | N/A | N/A | Yes | Yes | HTTP/3 negotiates `h3` via QUIC TLS 1.3; the QUIC listener only accepts connections with `h3` ALPN. |
| Origin HTTP/3 discovery / Alt-Svc caching | N/A | N/A | N/A | Yes | `Http3OriginCapabilityCache` stores per-origin H3 capability with TTL from `Alt-Svc: h3=...; ma=...` headers; all protocols use the cache for origin selection when `EnableHttp3 = true`. |
| Stream multiplexing | N/A | N/A | Yes | Yes | HTTP/2: concurrent streams tracked per connection in `Http2Helper`. HTTP/3: QUIC bidirectional streams, one per request/response pair. |
| HPACK header compression | N/A | N/A | Yes | N/A | HTTP/3 uses QPACK (RFC 9204); see QPACK row in the HTTP/3 section below. |
| Flow control (`WINDOW_UPDATE`) | N/A | N/A | Yes | N/A | HTTP/3 relies on QUIC transport-layer flow control; there is no HTTP/3-layer `WINDOW_UPDATE` frame. |
| Server push (`PUSH_PROMISE`) | N/A | N/A | No | No | Disabled for HTTP/2 (`SETTINGS_ENABLE_PUSH=0`). Removed from HTTP/3 by RFC 9114. |
| `PING` / keepalive frames | N/A | N/A | Yes | N/A | HTTP/3 uses QUIC PING at the transport layer; there is no HTTP/3-layer PING frame. |
| `SETTINGS` negotiation | N/A | N/A | Yes | Yes | HTTP/3 SETTINGS are sent on the outbound unidirectional control stream (RFC 9114 §7.2.4). |
| `RST_STREAM` / per-stream cancellation | N/A | N/A | Yes | Yes | HTTP/3 uses QUIC `RESET_STREAM`/`STOP_SENDING`; stream-level cancellation cleans up session state and guarantees exactly one `AfterResponse`. |
| `GOAWAY` / connection shutdown | N/A | N/A | Yes | Yes | HTTP/3 GOAWAY carries the last stream ID; `Http3Connection` sends and handles GOAWAY for graceful shutdown. |
| `MAX_CONCURRENT_STREAMS` admission | N/A | N/A | Yes | Yes | HTTP/2: advertised value is clamped to `ProxyResourceLimits.MaxConcurrentStreamsPerConnection` (default 1000; PublicFacing uses 256) and rewritten on the wire toward the client; the proxy enforces that cap only after the client's SETTINGS ACK (RFC 9113). Over-cap streams get `RST_STREAM(REFUSED_STREAM)` (Debug log). HTTP/3: `TransparentQuicProxyEndPoint.MaxInboundBidirectionalStreams` (default 100) limits concurrent request streams per QUIC connection. |
| Flow-control reservation timeout | N/A | N/A | Yes | N/A | HTTP/3 relies on QUIC's own idle-timeout and flow-control mechanisms. |

## Body handling and streaming

| Feature | HTTP/1.0 | HTTP/1.1 | HTTP/2 | HTTP/3 | Notes |
|---|---|---|---|---|---|
| Buffered body read/modify (`GetRequestBody`/`SetResponseBodyString`, etc.) | Yes | Yes | Yes | Yes | Body bytes buffered up to `MaxBufferedBodyBytes` (default 4 MiB); larger bodies are rejected. |
| Per-chunk streaming hooks (`OnRequestBodyWrite`/`OnResponseBodyWrite`) - plain HTTP | Yes | Yes | Yes | N/A | HTTP/3 is always TLS-encrypted (QUIC mandates TLS 1.3). |
| Per-chunk streaming hooks - TLS-decrypted connections | Yes | Yes | Yes | Yes | Native H3→H3: `OnRequestBodyWrite` fires per DATA frame during live origin relay (after `BeforeRequest`); `Http3OriginBridge` fires `OnResponseBodyWrite` per origin DATA frame. One-frame lookahead keeps `IsLastChunk` accurate. H1→H3 / H2→H3 translation bridges still buffer the request body before forwarding. |
| Synthetic streamed responses (`RespondStreaming`) | Yes | Yes | Yes | Yes | Chunked or fixed-length framing chosen automatically from the response headers you set. HTTP/2 runs the body on a background task so sibling multiplexed streams keep progressing. |
| Automatic decompression for body inspection (gzip/deflate/brotli) | Yes | Yes | Yes | Yes | Stacked encodings (e.g. `gzip, deflate`) are unwrapped layer-by-layer. |
| Buffered response compression (`server.responseCompression`, brotli/gzip) | Yes | Yes | H2→H1 bridge only | No | Opt-in. Buffers the body up to 1 MiB with a known `Content-Length`, sets `Content-Encoding` and `Vary: Accept-Encoding`, weakens a strong `ETag`. Not applied on H2↔H2, H3, or H1→H2 paths; `titanium validate` warns. |
| Streaming response compression (`responseCompression.mode: streaming`, brotli/gzip) | No | Yes | H2→H1 bridge only | No | Opt-in. Compresses while relaying with a flush per upstream chunk, no size limit, chunked framing (H1) or DATA frames (H2 bridge). A slow client holds the origin back, so memory stays bounded; a client abort closes the origin connection. Not applied to `text/event-stream`, `Range`/`206`, `no-transform`, an already encoded body, or when a body hook or `GetResponseBody` needs the plain bytes. HTTP/1.0 clients get identity. Keeps terminate-lite off. |
| Bounded request decompression (`server.requestDecompression`, gzip/br) | Yes | Yes | Session path | Session path | Opt-in. Decompresses a request body after the headers are decoded, drops `Content-Encoding`, sets `Content-Length`. A decompressed-size cap and a ratio limit answer `413`; a corrupt or truncated body answers `400`. Skips extended CONNECT, the compressed fast path, `Expect: 100-continue`, deflate and stacked encodings. Records `twp.body.decompressed_bytes` (`direction=request`). |
| gRPC-Web translation (route `grpcWeb: true`) | No | Yes | Yes | No | Opt-in, binary only (`application/grpc-web` / `+proto`), unary and server-streaming. Rewrites the request to `application/grpc` and sends the origin trailers as a final length-prefixed frame with flag `0x80`. Needs an HTTP/2 origin: H2 clients use the per-stream dispatch bridge, H1.1 clients the H1→H2 bridge (`UpstreamHttpProtocol` + `AllowHttpProtocolTranslation`). `application/grpc-web-text` is not translated. Preflights use the route `cors` policy. |
| Multipart/form-data boundary-aware streaming | Yes | Yes | Yes | Yes | Multipart request bodies are observed incrementally without buffering the full body. |
| Bounded body streaming | Yes | Yes | Yes | Yes | `BoundedBodyPipe` wraps the underlying pipe; reads beyond `MaxBufferedBodyBytes` fail fast rather than OOM-ing the process. |

## Interception APIs

| Feature | HTTP/1.0 | HTTP/1.1 | HTTP/2 | HTTP/3 | Notes |
|---|---|---|---|---|---|
| Header/body modification in `BeforeRequest`/`BeforeResponse` | Yes | Yes | Yes | Yes | Every HEADERS block is fully decoded/transcoded (HPACK for h2, QPACK for h3), so mutations made in the event handler are re-encoded and relayed rather than passed through opaquely. |
| Synthetic responses (`Ok`, `Respond`, `Redirect`, `GenericResponse`) from `BeforeRequest` | Yes | Yes | Yes | Yes | The request is never forwarded upstream. HTTP/1.x drains an unread body for keep-alive reuse; native HTTP/3 aborts the unread request half (avoids hanging on endless uploads). |
| `Respond` replacing an already-received response from `BeforeResponse` | Yes | Yes | Yes | Yes | The origin's own response body, if still arriving, is discarded in favor of the replacement. |
| `RespondStreaming` (synthetic streamed body) | Yes | Yes | Yes | Yes | See "Synthetic streamed responses" above for framing details. |
| `AfterResponse` / per-request disposal | Yes | Yes | Yes | Yes | Every HTTP/3 stream — whether it completes normally, is reset, or is still open when the QUIC connection tears down — gets exactly one `AfterResponse` invocation and one `SessionEventArgs.Dispose()`, guaranteed by an atomic `FinalizedFlag`. |
| `SessionEventArgsBase.Timing` (`HttpRequestTiming`) milestones | Yes | Yes | Yes | Yes | Allocated only when `EnableRequestTimingCapture` is true. All five milestones are stamped for HTTP/3: `RequestHeadersReceivedAt` (after QPACK decode), `ConnectionReadyAt` (pool lease, with `UpstreamConnectionReused` flag), `RequestSentAt` (after `CompleteWrites`), `ResponseHeadersReceivedAt` (final non-1xx response), and `CompletedAt` (always, even on error). |

## HTTP/2 safety and frame validation

| Feature | HTTP/2 | Notes |
|---|---|---|
| Frame size bounds | Yes | Frames longer than 16384 bytes are rejected with a `FRAME_SIZE_ERROR` connection error. A relayed `SETTINGS_MAX_FRAME_SIZE` is rewritten to 16384 so neither peer is told a larger value is acceptable. |
| SETTINGS parameter validation | Yes | Unknown parameters are silently ignored per RFC 7540 §6.5; out-of-range values for known parameters (`INITIAL_WINDOW_SIZE`, `MAX_FRAME_SIZE`, `HEADER_TABLE_SIZE`) trigger a `PROTOCOL_ERROR`. |
| CONTINUATION frame safety | Yes | A HEADERS frame with `END_HEADERS` clear must be followed by CONTINUATION frames on the same stream; any intervening frame triggers a `PROTOCOL_ERROR` connection error, closing the connection. |
| Decoded header list size limit | Yes | HPACK-decoded header list bytes that exceed `MaxDecodedHeaderListBytes` (default 64 KiB) cause the stream to be reset with `RST_STREAM(ENHANCE_YOUR_CALM)` rather than forwarded. The same value is advertised as `SETTINGS_MAX_HEADER_LIST_SIZE` (clamp-or-inject on relayed SETTINGS, and on proxy-owned prefaces), so a compliant peer may refuse an over-cap list itself before the proxy's RST/502 that names the config key. |
| RFC 8441 WebSocket over HTTP/2 (extended CONNECT) | Yes | `EnableRfc8441 = true` enables extended-CONNECT negotiation. Three tunnel paths are fully implemented: **h2-client→h1-origin bridge** – the proxy validates required pseudo-headers, opens an HTTP/1.1 origin connection, performs the WebSocket upgrade handshake, preserves negotiated subprotocol/extensions, and relays DATA frames bidirectionally through bounded per-stream buffers; **native h2↔h2 tunnel** – when the origin advertises `SETTINGS_ENABLE_CONNECT_PROTOCOL=1`, the proxy forwards the extended CONNECT HEADERS decoded and re-encoded (preserving `:protocol`, `:authority`, `:scheme`, `:path`, and all application headers), marks the stream established on a final 2xx response, then raw-relays DATA frames for both directions without HTTP body buffering; `DataSent`/`DataReceived` events still fire with the unpadded tunnel payload; **h1-client→h2-origin bridge** – on the HTTP/1.1-to-h2 translation bridge, `Upgrade: websocket` is translated into extended CONNECT (synthesizing `101` + `Sec-WebSocket-Accept` for the client) when the origin advertises the setting, otherwise the proxy falls back to a dedicated HTTP/1.1 origin connection for that WebSocket; with `EnableRfc8441=false` that bridge still returns synthetic `501 Not Implemented`. Per-leg SETTINGS negotiation is independent: the client's and origin's `ENABLE_CONNECT_PROTOCOL` preferences are never cross-forwarded; the wire value toward the client is this connection's own capability (it may stay 1 even when the origin sent 0 so proxy-served tokens can work). Invalid `SETTINGS_ENABLE_CONNECT_PROTOCOL` values and the forbidden 1→0 downgrade are each connection-level `GOAWAY(PROTOCOL_ERROR)` errors. An h2 client whose origin does not advertise the setting gets `REFUSED_STREAM` rather than forwarding malformed HEADERS. `Request.ExtendedConnectProtocol` exposes the `:protocol` token to `BeforeRequest` handlers; `Request.UpgradeToWebSocket` returns `true` for both RFC 8441 and HTTP/1.1 WebSocket upgrades. Calling `GetRequestBody`/`GetResponseBody` on an established extended CONNECT stream throws `InvalidOperationException` (these are unbounded duplex streams, not finite HTTP bodies). Post-establishment HEADERS/trailers on the tunnel stream are rejected with `RST_STREAM(PROTOCOL_ERROR)`. DATA combined with `END_STREAM`, independent per-direction half-closes, resets, and connection shutdown are handled without dropping payloads or leaking tunnel work. Only the `websocket` protocol token is implemented; unsupported `:protocol` values return `501 Not Implemented` after running `BeforeRequest` (allowing handlers to synthesize their own response). Extended CONNECT inherits the existing explicit-proxy `Via` header policy. |

## HTTP/2 error visibility: retryable hide vs honest admission

Two principles apply — do not collapse them into “never show the client an origin problem”:

1. **Hide retryable connection failures when safe.** HTTP/1.x `RetryableServerConnectionException` and the H1→H2 bridge’s one-shot replay after origin `GOAWAY` (stream never processed) retry on a fresh upstream so the client often never sees the blip. Benign disconnects / cancellations log at Debug.
2. **Keep stream admission and peer RST semantics honest.** Native h2↔h2 MITM relays origin `RST_STREAM` (including `REFUSED_STREAM` under load-shed). When the client opens more streams than the ACKed `SETTINGS_MAX_CONCURRENT_STREAMS` budget, the proxy sends `RST_STREAM(REFUSED_STREAM)` — browsers may briefly show a protocol error and reload. That is expected capacity signaling, not a leaked origin failure after a failed retry. Capacity refuses log at Debug; Rapid Reset / framing violations stay Error.

See also the advertised=enforced consolidation in [Migration from 4.x](Migration-from-4.x#user-content-http2-continuation-and-reset-abuse-budgets).

## WebSocket safety

| Feature | Support | Notes |
|---|---|---|
| Reserved opcode rejection | Yes | WebSocket frames with opcodes not defined by RFC 6455 (or not enabled by a negotiated extension) are rejected by closing the WebSocket with status `1002 Protocol Error`. |
| Control frame size / fragmentation | Yes | Control frames (Close, Ping, Pong) exceeding 125 bytes or marked as fragmented are rejected per RFC 6455 §5.5. |
| Extension bit stripping | Yes | RSV1/RSV2/RSV3 bits set without a corresponding negotiated extension trigger frame rejection; extension bits are stripped from relayed frames. |
| Maximum frame payload size | Yes | The declared payload length is validated against `MaxWebSocketFramePayloadBytes` (default 16 MiB) *before* any payload is buffered — frames exceeding it are rejected with a `1009 Message Too Big` close, without ever allocating the oversized buffer. Reserved bits in a 64-bit declared length, and lengths exceeding `int.MaxValue`, are rejected the same way. |

## Proxying, auth, and misc

| Feature | Support (H1.0/H1.1/H2) | HTTP/3 | Notes |
|---|---|---|---|
| Explicit, transparent, and SOCKS4/5 endpoints | Yes | Yes | H1/H2: `ExplicitProxyEndPoint`, `TransparentProxyEndPoint`, `SocksProxyEndPoint`. HTTP/3: `TransparentQuicProxyEndPoint`, dual-listen `TransparentProxyEndPoint.EnableHttp3`, explicit `ExplicitProxyEndPoint.EnableHttp3` (default false), and UDP-only `ExplicitQuicProxyEndPoint`. CLI: `type: explicit` (`enableHttp3`, `altSvc` with `host` / `port`), `type: explicit-quic`, `type: transparent`, `type: quic` / `transparent-quic`. |
| Upstream proxy chaining (HTTP/HTTPS/SOCKS) | Yes | Yes | H1/H2: static, per-request (`GetCustomUpStreamProxyFunc`), or system-gateway detection. `ExternalProxyType.Http`, `ExternalProxyType.Https` (TLS is established to the proxy before any `Proxy-Authorization`/`CONNECT`/request byte is written), `Socks4`, and `Socks5`. HTTP/3: `Http3OriginBridge` mirrors the full upstream-proxy resolution logic (static → per-request callback → system gateway). Because `System.Net.Quic` does not support HTTP CONNECT tunnelling or SOCKS5 UDP ASSOCIATE, a configured upstream proxy causes `QuicProxyNotSupportedException` to be thrown and the request automatically falls back to `ForwardOverTcpAsync` where standard proxy rules apply. |
| Proxy Basic authentication (`Proxy-Authorization`) | Yes | Yes | Explicit HTTP/3 `CONNECT` and ordinary HTTP/3 requests check `Proxy-Authorization`. A 407 carries `proxy-authenticate` and omits `proxy-connection`. When any downstream proxy-auth callback is set (`ProxyBasicAuthenticateFunc`, `ProxyDigestAuthenticateFunc`, `ProxyBearerAuthenticateFunc`, `ProxyNegotiateAuthenticateFunc`, or `ProxySchemeAuthenticateFunc`), HTTP/3 skips the session-less fast path. Each scheme is served only by its own callback, so a configured Basic callback never claims a `Digest` or `Bearer` request. |
| Proxy Digest authentication (RFC 7616) | Yes | Yes | `ProxyDigestAuthenticateFunc` returns the credentials that let the proxy verify the response (`Password`, or a precomputed `Ha1` when it must not hold plaintext). MD5 and SHA-256 with `qop=auth` are implemented; `auth-int` is refused because it needs the request body before authenticating it. Nonces are HMAC-signed per process (an expired-but-genuine nonce re-challenges with `stale=true` rather than failing), and a replayed `nc` for one nonce/user pair is rejected. |
| Proxy Bearer authentication | Yes | Yes | `ProxyBearerAuthenticateFunc` receives the token verbatim from `Proxy-Authorization: Bearer …`; the proxy adds no parsing beyond the scheme split. |
| Downstream `Proxy-Authorization: Negotiate` / `NTLM` / `Kerberos` acceptor | Yes (h1.1) | No | `ProxyNegotiateAuthenticateFunc` enables a built-in `NegotiateAuthentication` acceptor that runs the token exchange itself and asks the callback only whether the authenticated identity may use the proxy. State is per client connection and released on completion, failure, or disconnect. The authenticated `IIdentity` is exposed as `SessionEventArgsBase.RemoteIdentity`. Connection-oriented, so RFC 7540 §9.2.3 rules it out for HTTP/2 and HTTP/3. |
| Windows authentication (Kerberos/NTLM) to upstream servers | Yes (h1.1); not applicable to h2 | N/A | Cross-platform: outbound negotiation uses `System.Net.Security.NegotiateAuthentication`, so it runs on Windows (SSPI), Linux (GSSAPI), and macOS (GSS.framework); a host with no usable package reports an authentication failure instead of throwing. `WinAuthCredentialsProvider` supplies the credentials for both origin 401 and upstream proxy 407. NTLM/Negotiate is connection-oriented; RFC 7540 §9.2.3 excludes it from HTTP/2. HTTP/3 shares the same exclusion and additionally runs over QUIC where connection-oriented auth is impractical. |
| Upstream proxy Digest authentication | Yes | Yes | An upstream `407 Proxy-Authenticate: Digest` on a `CONNECT` (`TcpConnectionFactory`) or a plain HTTP request (`Handle407ProxyAuthorization`) is answered from the upstream proxy's `UserName`/`Password`, with the nonce, algorithm, and opaque value taken from the challenge. Negotiate and Basic on the same hop continue to work. |
| Mutual TLS to upstream servers | Yes (all TCP protocols) | Yes | `ServerCertificateValidationCallback` fires for QUIC origin connections via `QuicConnectionFactory`; QUIC always uses TLS 1.3 so certificate validation is always active. |
| Upstream connection pooling | Yes | Yes | H1/H2: `TcpConnectionPool`. HTTP/3: `QuicConnectionPool` leases live `QuicConnection` objects per origin; pool is drained on `ProxyServer.Stop()`. |
| Per-connection upstream HTTP version policy | Yes | Yes | H1/H2: `UpstreamHttpProtocol`/`AllowHttpProtocolTranslation` on `BeforeSslAuthenticateEventArgs`. HTTP/3: `BeforeQuicAuthenticateEventArgs.UpstreamHttpProtocol` (per-connection) and `SessionEventArgs.UpstreamHttpProtocol` (per-stream override). |
| `BeforeQuicAuthenticate` connection event | N/A | Yes | Fired once per accepted QUIC connection (analogous to `BeforeSslAuthenticate` for TCP); allows per-connection protocol pinning, custom cert validation, and connection rejection. |
| Origin HTTP/1.0 request-version normalization | Yes | N/A | `ProxyServer.OriginHttpVersionPolicy`; not applicable when the origin connection is HTTP/3. |
| `Via` header injection | Yes | Yes | `ViaHeaderPseudonym` defaults to `"titanium-web-proxy"`, appending `Via: {version} {pseudonym}` for all protocol versions including HTTP/3 (version token `"3.0"`). Loop detection checks across all `Via` fields and refuses with `508 Loop Detected`. |
| Authentication retry bounds | Yes | N/A | NTLM/Negotiate 407/401 loops are capped at 3 round-trips for TCP protocols; not applicable to HTTP/3. |

## HTTP/3 (QUIC)

The library property `ProxyServer.EnableHttp3` defaults to off. CLI and Inspector enable HTTP/3 toward
origin servers when `QuicListener.IsSupported` is true. Explicit HTTP/3 on the listener stays off unless
the listener opts in. A silent QUIC origin is replayed over TCP only for a safe bodiless request, and only when that QUIC
connection has not delivered a response in the last 30 seconds. A busy connection is left alone.
The first request on an idle connection can still be replayed. Operators who do not want QUIC set
an upstream policy of HTTP/2 or HTTP/1.1.
It requires the MsQuic native library and `System.Net.Quic.QuicListener.IsSupported == true` at runtime.
CLI/Inspector Release zips bundle natives per RID (Windows uses OS MsQuic on Win11/Server 2022+).
NuGet library hosts install system `libmsquic` on Linux/macOS (or bundle with `@loader_path` on macOS) — see [HTTP-3](HTTP-3).
The H3-related rows below are the HTTP/3 legs of the [protocol bridges](#user-content-protocol-bridges) matrix.

| Feature | Support | Notes |
|---------|---------|-------|
| Inbound HTTP/3 (client → proxy over QUIC) | Yes | `TransparentQuicProxyEndPoint`, dual-listen reverse `TransparentProxyEndPoint.EnableHttp3`, explicit `ExplicitProxyEndPoint.EnableHttp3` (default false; Alt-Svc off unless backed by UDP), and UDP-only `ExplicitQuicProxyEndPoint`. OS system-proxy APIs stay TCP-only. |
| QPACK header compression | Yes | **Static table** (always active): RFC 9204 static-table indexed encoding and literal encoding. **Dynamic table** (opt-in): set `ProxyServer.EnableQpackDynamicTable = true` to enable RFC 9204 §3 dynamic table synchronisation. When enabled, the proxy advertises `SETTINGS_QPACK_MAX_TABLE_CAPACITY = 4096` and `SETTINGS_QPACK_BLOCKED_STREAMS = 0` to the client (it never blocks a stream waiting on dynamic-table insertions); inbound Required Insert Count decoding and encoder-stream Set Capacity are capped at that 4096; opens the QPACK encoder/decoder unidirectional control streams; tracks per-connection inbound and outbound tables in `QpackDynamicTable`; implements RFC 9204 §4.5 Base-relative and post-base index resolution in the decoder; immediately raises `QPACK_DECOMPRESSION_FAILED` if a field section's Required Insert Count is not yet satisfied; and sends Section Acknowledgments on a bounded `Channel`. The static-only path (`requiredInsertCount == 0`, the default) is unchanged for RPS. |
| HTTP/3 frame codec | Yes | HEADERS, DATA, SETTINGS, GOAWAY, and unknown/reserved frame types per RFC 9114. |
| Per-stream request/response lifecycle | Yes | `BeforeRequest`, `BeforeResponse`, `AfterResponse` (exactly once per stream), `Via` header injection, per-stream `UpstreamHttpProtocol` override, `ConnectTimeout` override. |
| Outbound H3→H3 (proxy → origin over QUIC) | Yes | `QuicConnectionPool` leases a live `QuicConnection` per origin; streams are opened per-request. |
| Outbound H3→H2 bridge | Yes | Falls through to `TcpConnectionFactory` with h2 ALPN when `UpstreamHttpProtocol.Http2` is set. |
| Outbound H3→H1.1 bridge | Yes | Falls through to `TcpConnectionFactory` with default ALPN negotiation. |
| Inbound H1.1/H2 → H3 origin bridge | Yes | H1.1: `RequestHandler` / `Http3OriginBridge.ForwardAsync` when H3 is selected. H2: cold CONNECT-time `SendHttp2ToHttp3Bridge` when H3 is selected; mid-connection upgrades on an existing H2↔H2 MITM relay are not taken. |
| Alt-Svc discovery | Yes | Response `Alt-Svc: h3=":443"; ma=86400` headers are parsed and cached in `Http3OriginCapabilityCache` with the advertised max-age TTL, enabling H3 on later Auto-mode CONNECTs / new HTTP/1.1 requests. Background QUIC warm-up starts when the cache is filled. Mid-connection H2↔H2 streams are not upgraded. |
| HTTPS/SVCB DNS discovery | Yes | Defaults to on when `EnableHttp3` is on (`ProxyServer.EnableHttpsSvcbDnsDiscovery`). Auto-mode discovery is **background-only**: CONNECT/request paths consult `Http3OriginCapabilityCache` and never await DNS. `UdpSvcbDnsResolver` performs RFC 9460 HTTPS RR queries over UDP to `DnsServerEndPoint` (default: first usable OS-configured plain-UDP DNS server; never a public third-party fallback). NXDOMAIN / NOERROR-without-h3 are definitive negatives; SERVFAIL/REFUSED/timeouts use short transient backoff. |
| `BeforeQuicAuthenticate` event | Yes | Fired once per accepted QUIC connection (analogous to `BeforeSslAuthenticate`); allows setting `UpstreamHttpProtocol`, custom cert validation, and `AllowHttpProtocolTranslation` per connection. |
| `IOriginalDestinationResolver` | Yes | Plug-in interface for resolving the pre-NAT (real) destination of a transparently intercepted QUIC connection. |
| QUIC connection pool drain on stop | Yes | `QuicConnectionPool.DrainAsync` is called during `ProxyServer.Stop`/`DrainAsync`/`Dispose`. |
| QUIC control stream (server→client) | Yes | `Http3Connection` sends its own outbound control stream with a SETTINGS frame on startup, including `SETTINGS_MAX_FIELD_SECTION_SIZE = MaxDecodedHeaderListBytes` (and the same on the origin-facing control stream). HEADERS / trailers payloads are capped at that size. |
| Server push | No | Not defined in RFC 9114 (server push was removed from HTTP/3). |
| 0-RTT / early data | No | Not supported by `System.Net.Quic`; all connections start with a 1-RTT handshake. |
| QUIC connection migration | No | `System.Net.Quic` does not expose migration APIs in .NET 10. |

| Property | Default | Description |
|----------|---------|-------------|
| `MaxDecodedHeaderListBytes` | 65,536 (64 KiB) | Maximum decoded HTTP/2 / HTTP/3 header list size. Advertised as `SETTINGS_MAX_HEADER_LIST_SIZE` / `SETTINGS_MAX_FIELD_SECTION_SIZE`. Streams exceeding this are reset with `RST_STREAM(ENHANCE_YOUR_CALM)` (or the HTTP/3 equivalent). |
| `MaxBufferedBodyBytes` | 4,194,304 (4 MiB) | Maximum body bytes buffered for body-read hooks, authentication retry, and related features. Reads beyond this limit fail fast. |
| `MaxWebSocketFramePayloadBytes` | 16,777,216 (16 MiB) | Maximum WebSocket frame payload size in intercepted sessions. Frames exceeding this are rejected. |
| `ViaHeaderPseudonym` | `"titanium-web-proxy"` | Token appended to `Via` headers on forwarded requests and responses. Set to an empty string to disable. Loop detection rejects incoming requests whose `Via` already contains this token with `508 Loop Detected`. |
| `CompatibilityMode100Continue` | `false` | Sends a synthetic `100 Continue` to the client before reading the request body when `Enable100ContinueBehaviour = false`, preventing deadlock with strict `Expect: 100-continue` clients. |
| `EnableRfc8441` | `false` | Enables WebSocket over HTTP/2 (RFC 8441) and HTTP/3 (RFC 9220). When enabled, the proxy advertises `ENABLE_CONNECT_PROTOCOL=1` to h2 and h3 clients and also bridges HTTP/1.1 `Upgrade: websocket` onto h2 origins (extended CONNECT, or HTTP/1.1 fallback when the origin lacks the setting). For h2 clients: if the origin is HTTP/2 and advertises the setting, native h2↔h2 DATA relay is used; if the origin is HTTP/2 and does not, the stream is reset with `REFUSED_STREAM`; if the origin is HTTP/1.1, the h2→h1 WebSocket upgrade bridge is used. For h3 clients: HTTP/1.1, HTTP/2, and HTTP/3 origins are bridged (native extended CONNECT when the origin advertises the setting; otherwise HTTP/1.1 fallback). |
| `EnableHttp3` | `false` | Library default. CLI and Inspector turn HTTP/3 on when QUIC is supported. See [HTTP-3](HTTP-3). |
| `EnableQpackDynamicTable` | `false` | Enables QPACK dynamic table synchronisation per RFC 9204 (full Base-relative decode). Requires `EnableHttp3 = true`. See [HTTP-3](HTTP-3) for details. |
| `EnableHttpsSvcbDnsDiscovery` | inherits `EnableHttp3` | Enables proactive HTTP/3 capability discovery via HTTPS/SVCB DNS queries (RFC 9460). Background-only in Auto mode; first-connection H3 adoption otherwise comes from `Alt-Svc`. |
| `PolicyModes[Http2RelayValidation]` | `Disabled` (`Balanced`) / `Enforce` (`PublicFacing`) | Controls HPACK semantic validation on the H2↔H2 compressed-relay path when interception is off. `Disabled` = verbatim HPACK relay (maximum throughput). `Observe` = decode and log without rejecting. `Enforce` = decode and `GOAWAY(PROTOCOL_ERROR)` on RFC 9113 §8.3 violations. |
| `DnsServerEndPoint` | OS-configured UDP DNS (best-effort) | UDP endpoint for HTTPS/SVCB queries. Does not honor NRPT/DoH/VPN split-DNS; assign explicitly to override. When none is discoverable, proactive discovery is skipped. |

## Where to look for more detail

- [MASQUE](MASQUE) - CONNECT-UDP over HTTP/2 and HTTP/3, including QUIC DATAGRAM frames and inner QUIC termination.
- [Streaming Bodies](Streaming-Bodies) - the `OnRequestBodyWrite`/`OnResponseBodyWrite`/`RespondStreaming` APIs in depth.
- [HTTP/3](HTTP-3) - HTTP/3 and QUIC setup, including explicit HTTP/3 and `EnableHttp3`.
- [Home](Home) - general usage and the rest of the public API surface.
