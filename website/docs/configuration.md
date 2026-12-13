# Configuration (`twp.yaml`)

Native schema version **7.1**. For CLI operators: start with a minimal reverse file, then add routes, certificates, or Plus as needed.

**Next:** copy the minimal reverse below → `titanium test -c twp.yaml` → `titanium run -c twp.yaml`.

## Minimal reverse

```yaml twp
schemaVersion: "7.1"
listeners:
  - host: "127.0.0.1"
    port: 8000
    decryptSsl: false
    forwardHost: "127.0.0.1"
    forwardPort: 8080
```

```shell
titanium test -c twp.yaml
titanium run -c twp.yaml
```

`forwardHost` / `forwardPort` is the classic single-origin reverse (no route table). For path-based routing and load balancing, add `routes` and `clusters` below.

## Top-level shape

```yaml twp
schemaVersion: "7.1"
listeners: []
routes: []
clusters: []
plugins: []
staticFiles: null
plus: null
certificates: null
logging: null
server: null
```

Engine knobs live under `server:` ([reference](#server-reference)). Plus feature options stay under `plus:` / `plus.options` — Plus does **not** configure the engine.

## Listeners

| Field | Type | Notes |
|-------|------|-------|
| `host` | string | Bind address. Default `0.0.0.0` (all IPv4 interfaces). `*` is the same as `0.0.0.0`. Use `127.0.0.1` for localhost only. |
| `port` | int | Default `8000`. `0` is an OS-chosen (ephemeral) port. Inspector toolbar `*` / empty means the same. |
| `decryptSsl` | bool | Terminate TLS / decrypt HTTPS (man-in-the-middle when used for MITM) |
| `type` | string? | `explicit`, `transparent`, `socks`, `quic`, `masque`, `udp`, or `webtransport` (null uses ForwardHost heuristics). `masque` is an opt-in CONNECT-UDP relay; see the [MASQUE wiki page](https://github.com/justcoding121/titanium-web-proxy/wiki/MASQUE). `webtransport` terminates a capsule session and opens a pinned HTTP origin; see [WebTransport listeners](#webtransport-listeners). `udp` is a datagram relay; see [UDP listeners](#udp-listeners) |
| `acceptConnectTcp` | bool | Opt-in `:protocol=connect-tcp` on this listener. Explicit listeners may also inherit `server.enableConnectTcp`. HTTP/3 still answers 501. |
| `acceptWebTransport` | bool | Opt-in `:protocol=webtransport` / `Upgrade: webtransport` on this listener. Explicit listeners may also inherit `server.enableWebTransport`. HTTP/3 still answers 501. |
| `acceptConnectUdp` | bool | Opt-in `:protocol=connect-udp` on a non-`masque` listener, using the same `masque` policy block. Authentication fails closed unless credentials are set or `masque.requireAuth` is false. |
| `masque` | object? | CONNECT-UDP policy (`requireAuth`, `credentials`, `allowedPorts`, `blockPrivateTargets`, tunnel caps). Required shape when `type` is `masque` or `acceptConnectUdp` is true. |
| `webTransport` | object? | Terminate-listener options when `type` is `webtransport` (`originHost`, `originPort`, `originHttps`, `requireAuth`, `credentials`, session caps, `allowHttp11Upgrade`). |
| `forwardHost` / `forwardPort` | string / int | Classic single-origin reverse (no route table) |
| `enableHttp2` | bool? | `false` forces H1 globally; null inherits `server` / proxy default |
| `enableHttp3` | bool? | Per-listener; any `false` disables global H3 |
| `maxCachedConnections` | int? | Per-endpoint pool depth |
| `maxConcurrentClients` | int? | Per-endpoint admission cap |
| `genericCertificateName` | string? | Fallback hostname when SNI is absent |
| `maxInboundBidirectionalStreams` / `maxInboundUnidirectionalStreams` | int? | QUIC stream caps |
| `handshakeTimeoutSeconds` / `idleTimeoutSeconds` | int? | QUIC timeouts. On a `passthrough` listener, `idleTimeoutSeconds` closes a connection with no bytes in either direction for that long (`0`, the default, never) |
| `passthrough` | bool | Copy TCP bytes to the upstream without parsing. See [TCP passthrough with SNI](#tcp-passthrough-with-sni) |
| `sniRoutes` | list | Passthrough only. Each entry has `serverName` (exact or `*.example.com`) and `clusterId` |
| `sniDefaultClusterId` | string? | Passthrough only. Cluster for a client with no match, no server name, or no ClientHello |
| `sniReadTimeoutSeconds` | int? | Passthrough only. How long to wait for the ClientHello, 1 to 60. Default `5` |
| `sendProxyProtocol` | string? | Passthrough only. `none` (default) or `v2` |
| `clusterId` | string? | `udp` only. Cluster that supplies the upstream for each new session. Use it or `forwardHost` / `forwardPort`, not both |
| `maxSessions` | int? | `udp` only. Open sessions across the listener, 1 to 1,000,000. Default `10000` |
| `maxSessionsPerClient` | int? | `udp` only. Open sessions for one client IP. Default `256`, at most `maxSessions` |
| `maxDatagramBytes` | int? | `udp` only. Largest datagram relayed, 1 to 65507. Default `1500` |
| `maxDatagramsPerSecondPerClient` | int? | `udp` only. Datagrams per second one client IP may send. Default `10000` |
| `sessionAffinity` | string? | `udp` only. `clientEndpoint` (the only value and the default) |

On a `udp` listener `idleTimeoutSeconds` is how long a session may go without a datagram in either direction (1 to 86400, default `30`).

### SOCKS listeners

A `type: socks` listener speaks SOCKS4, SOCKS4a, and SOCKS5. Two optional blocks tune it; both are ignored on other listener types.

| Field | Type | Notes |
|-------|------|-------|
| `auth.users` | list | `username:password` pairs accepted through RFC 1929. Use `auth.usersFile` for a mounted secret |
| `auth.usersFile` | string? | One `username:password` per line, read at startup. `#` starts a comment |
| `auth.gssapi` | bool | Offer RFC 1961 GSS-API (`0x01`) so a client authenticates with its platform Negotiate/Kerberos credential |
| `auth.gssapiPackage` | string? | Package the GSS-API acceptor offers. Null keeps `server.proxyAuth.negotiatePackage`, then `Negotiate` |
| `socks.handshakeTimeoutSeconds` | int? | Time a client has for the greeting, authentication, and request. Default `30` |
| `socks.bindTimeoutSeconds` | int? | Time a `BIND` waits for its inbound peer. Default `60` |
| `socks.bindRequiresExpectedAddress` | bool | Only accept the `BIND` peer the client named. Default `false` |
| `socks.verifyConnectBeforeReply` | bool | Connect the target before granting, so an unreachable target answers `REP=0x05`/`0x04` instead of a tunnel that closes. Default `false` |

```yaml twp-fragment
listeners:
  - host: "0.0.0.0"
    port: 1080
    type: socks
    decryptSsl: false
    auth:
      usersFile: "secrets/socks-users.txt"
      gssapi: true
    socks:
      handshakeTimeoutSeconds: 15
      verifyConnectBeforeReply: true
```

A listener is never silent about a failed request: SOCKS4 answers `CD=91` when a request is rejected, unsupported, or cannot be satisfied, and SOCKS5 answers `0x01`/`0x03`/`0x04`/`0x05`/`0x06`/`0x07`/`0x08` for the matching failure (general, network unreachable, host unreachable, refused, TTL expired, command unsupported, address type unsupported). GSS-API declines message protection, which RFC 1961 §4 allows a server to do.

### TCP passthrough with SNI

A passthrough listener copies bytes between the client and an upstream and never decrypts them. With `sniRoutes`, it first reads the client's TLS ClientHello, takes the server name from it, and sends the connection to a cluster. The ClientHello bytes are forwarded unchanged, so the origin completes the handshake and presents its own certificate.

```yaml twp-fragment
listeners:
  - port: 443
    type: transparent
    passthrough: true
    decryptSsl: false
    sniRoutes:
      - serverName: "api.example.com"
        clusterId: tcp-api
      - serverName: "*.example.com"
        clusterId: tcp-web
    sniDefaultClusterId: tcp-web
    sniReadTimeoutSeconds: 5
    idleTimeoutSeconds: 300
    sendProxyProtocol: v2
```

The clusters are ordinary clusters, defined as in [Routes & clusters](#routes-clusters):

```json
{
  "clusters": [
    {
      "id": "tcp-api",
      "algorithm": "LeastRequests",
      "destinations": [
        { "id": "api1", "address": "10.0.0.11", "port": 443 },
        { "id": "api2", "address": "10.0.0.12", "port": 443 }
      ]
    },
    {
      "id": "tcp-web",
      "destinations": [{ "id": "web1", "address": "10.0.0.21", "port": 443 }]
    }
  ]
}
```

- **Match order.** An exact name wins. Otherwise the longest matching `*.suffix` wins (`*.api.example.com` beats `*.example.com`, and `*.example.com` also matches `a.b.example.com` but not `example.com`). Then `sniDefaultClusterId`, then `forwardHost`. Names compare without regard to case. With none of those, the connection is closed.
- **No server name.** A client that connects by IP address, sends no `server_name`, speaks something other than TLS, or stays silent for `sniReadTimeoutSeconds` (a protocol where the server speaks first) is treated as having no name. Whatever it already sent is forwarded.
- **Balancing.** The cluster's algorithm, weights, priorities, caps, and passive health apply to connections the same way they do to requests. A connect that fails is tried against another destination, up to the smaller of 3 and the number of eligible destinations, and each failure counts toward passive ejection. Open connections count as active requests for `LeastRequests`.
- **Half-close.** When one side sends EOF, the proxy shuts down sending to the other side and lets the remaining direction finish for up to 30 seconds. A client that finishes its request and waits for the reply works.
- **`sendProxyProtocol: v2`.** Writes a PROXY protocol v2 header with the client and listener addresses to the upstream before any client bytes. The upstream must expect it. A cluster can set its own `sendProxyProtocol` (see below), which replaces the listener setting for connections routed to that cluster.
- **Validation.** Every `clusterId` must exist. `serverName` is an exact name or one leading `*.` label. At least one of `sniRoutes`, `sniDefaultClusterId`, or `forwardHost` is required on a passthrough listener, and `sniRoutes` requires `passthrough: true` and `decryptSsl: false`.
- **Metrics.** `twp.passthrough.connections{route,result}` counts finished connections. `route` is the matching `serverName` pattern, `default`, or `forward`. `result` is `ok`, `idle_timeout`, `grace_expired`, `connect_failed`, `no_destination`, `no_route`, `client_closed`, `cancelled`, or `error`. `twp.passthrough.bytes{direction}` counts bytes relayed (`in` is client to upstream, `out` is upstream to client).

Without `sniRoutes` and `sniDefaultClusterId`, a passthrough listener behaves as before: every connection goes to `forwardHost` and nothing is read ahead.

### WebTransport listeners

WebTransport here is an HTTP resource session (`:path` is the application path, or `Upgrade: webtransport` on HTTP/1.1). It is not a UDP relay. CONNECT-UDP stays on a `type: masque` listener or `acceptConnectUdp`.

Off unless `server.enableWebTransport` is true (explicit listeners only) or `listeners[].acceptWebTransport` is true. Those connections advertise `SETTINGS_ENABLE_CONNECT_PROTOCOL` and `SETTINGS_WT_MAX_SESSIONS=1`. HTTP/3 WebTransport answers `501` until the runtime exposes QUIC datagrams. Full bridge matrix: [WebTransport wiki](https://github.com/justcoding121/titanium-web-proxy/wiki/WebTransport).

`type: webtransport` is a TLS endpoint that accepts only WebTransport and opens a pinned HTTP origin. The client path is forwarded; the client does not choose the origin host.

```yaml twp-fragment
listeners:
  - type: webtransport
    host: 127.0.0.1
    port: 443
    webTransport:
      requireAuth: false
      originHost: 127.0.0.1
      originPort: 8443
      originHttps: false
      allowHttp11Upgrade: false
```

`connect-udp` and `websocket` on this listener are `501`. Authentication fails closed unless `requireAuth` is false or credentials are set. The listener does not set `server.enableRfc8441`.

### UDP listeners

A `type: udp` listener relays datagrams between clients and one upstream, for protocols such as DNS, syslog, or game traffic. It shares nothing with the HTTP paths, so a config may contain only UDP listeners.

```yaml twp
listeners:
  - host: "0.0.0.0"
    port: 5353
    type: udp
    clusterId: dns
    idleTimeoutSeconds: 30
    maxSessions: 10000
clusters:
  - id: dns
    destinations:
      - { id: dns-1, address: "10.0.0.53", port: 53 }
      - { id: dns-2, address: "10.0.0.54", port: 53 }
```

- **Sessions.** Each client endpoint (IP and port) gets a session with its own connected upstream socket. Every datagram from that client uses the same upstream, and replies are sent only to that client endpoint, so a third party cannot inject traffic into a session or use the relay to amplify.
- **Destination.** With `clusterId`, the load balancer picks a destination once, when the session opens. Unhealthy, draining, and maintenance destinations are skipped, and a change in health moves new sessions only. Existing sessions keep their upstream until they expire. With `forwardHost` and `forwardPort`, every session goes to that address, which must be an IP address or a name that resolves when the listener starts.
- **Health.** A send failure or an ICMP port-unreachable on a session's upstream counts as a failure for that destination. A reply clears the streak.
- **Idle expiry.** Sessions expire after `idleTimeoutSeconds` with no datagram in either direction. A single hashed timer wheel sweeps them, so there is no timer per session. Expiry is accurate to about one eighth of the timeout, and no more than one second.
- **Limits.** A datagram above `maxDatagramBytes` or an empty datagram is dropped. A new session beyond `maxSessions` or `maxSessionsPerClient` is dropped. A client IP that exceeds `maxDatagramsPerSecondPerClient` has the excess dropped. Datagrams from port 0 or from multicast, broadcast, or unspecified source addresses are dropped as malformed.
- **IPv4 and IPv6.** A `host` of `::` accepts both families. Upstream sockets use the family of their destination.
- **Windows.** The listener turns off `SIO_UDP_CONNRESET`, so a client that closed its port does not make the receive loop fail.
- **Drain.** On shutdown or drain the listener stops opening sessions, keeps relaying for open ones until they expire or the drain timeout passes, and then closes.
- **Not supported.** `proxyProtocol`, `decryptSsl`, `passthrough`, SNI routing, and the HTTP, MASQUE, and QUIC settings are rejected on a `udp` listener. Validation warns when a non-loopback `udp` listener has no authentication, because UDP has no handshake to authenticate.
- **Metrics.** `twp.udp.sessions.active` is the number of open sessions. `twp.udp.datagrams{direction}` and `twp.udp.bytes{direction}` count relayed datagrams and payload bytes (`in` is client to upstream, `out` is upstream to client). `twp.udp.dropped{reason}` counts datagrams not relayed, with `reason` one of `oversized`, `empty`, `malformed`, `rate_limited`, `session_cap`, `client_cap`, `draining`, `no_destination`, `resolve_failed`, or `upstream_error`.

## Observability

Request instruments on the `Titanium.Web.Proxy` meter stay quiet until a listener is attached:

- `twp.proxy.requests` counts completed requests, tagged `route`, `cluster`, `status_class`, `protocol`.
- `twp.proxy.request.duration` records seconds, tagged `route` and `status_class`.
- `twp.proxy.requests.active` is the in-flight gauge.
- `twp.proxy.requests.failed` counts failures, tagged `error`.
- `twp.proxy.bytes` counts bytes, tagged `direction`.

`server.requestId.enabled` and `server.tracing.enabled` are off by default. Turning either on leaves the terminate-lite path.

### Prometheus metrics (`server.metrics`)

Opt-in text exposition of the core meter. Off by default: with no `server.metrics` (or `enabled: false`) no meter listener exists and the request path costs what it did before.

```yaml twp
server:
  metrics:
    enabled: true
    host: 127.0.0.1   # default
    port: 9464        # default
```

`GET /metrics` serves counters as `_total`, up-down counters as gauges, and the request duration as a histogram with 14 fixed buckets from 1 ms to 30 s. Labels are limited to `route`, `cluster`, `status_class`, `protocol`, `error`, `direction`, `reason`, and `outcome`; at most 200 distinct `route` and 200 distinct `cluster` values are kept before the rest count as `other`. The endpoint is unauthenticated, so keep it on loopback or a private interface. Changing it needs a restart. The full instrument list is in the [Metrics wiki page](https://github.com/justcoding121/titanium-web-proxy/wiki/Metrics). A .NET host that already uses OpenTelemetry can instead call `AddMeter("Titanium.Web.Proxy")`.

### Admin listener (`server.admin`)

Opt-in probes, metrics, and version on a port of their own, never on a proxy listener. Off by default: with no `server.admin` (or `enabled: false`) no socket is opened and the request path is unchanged.

```yaml twp
server:
  admin:
    enabled: true
    host: 127.0.0.1             # default; any other address needs authTokenEnv
    port: 0                     # 0 picks a free port; the CLI prints "Admin: http://host:port"
    authTokenEnv: TITANIUM_ADMIN_TOKEN
    preStopDelaySeconds: 5      # keep serving after /readyz flips to 503, before the proxy drains
    readiness:
      requireHealthyClusters: false
```

| Path | Auth | Answer |
| --- | --- | --- |
| `GET /healthz` | none | `200` while the process runs. |
| `GET /readyz` | none | `200` once the config is loaded and the listeners are bound. Otherwise `503` with `{"status":"not_ready","reasons":[...]}` (`config_not_loaded`, `listeners_not_bound`, `draining`, `cluster_unhealthy:<id>`). It flips to `503` on SIGTERM or SIGINT, before the drain starts. |
| `GET /metrics` | bearer token | The same Prometheus text as `server.metrics`. |
| `GET /version` | bearer token | `{"version","commit","runtime","edition","config_hash"}`. |

`/metrics` and `/version` need `Authorization: Bearer <token>` when a token is configured (`authToken`, `authTokenEnv`, or `authTokenFile`; see [Secret references](#secret-references)). The check is constant time. A non-loopback `host` without a token is a configuration error. `requireHealthyClusters: true` also makes `/readyz` answer `503` while a cluster has no healthy destination. Changing `server.admin` needs a restart.

### Traces and metrics export (`server.telemetry`)

Opt-in OTLP export of request spans and the proxy meters, with W3C trace context carried through the proxy. Off by default: with no `server.telemetry` and no `OTEL_*` exporter variable, no listener is attached and the request path allocates nothing for tracing.

```yaml twp
server:
  telemetry:
    serviceName: edge-gateway        # default: titanium
    resourceAttributes:
      deployment.environment: prod
    otlp:
      endpoint: https://collector.example:4318   # default: http://localhost:4317 (grpc) or :4318 (http)
      protocol: http                 # grpc (default) | http
      headersEnv: OTLP_HEADERS       # NAME of a variable holding "key=value,key2=value2"; never the value
      timeoutMs: 10000
      insecure: false                # plain HTTP for an endpoint written without a scheme
    traces:
      enabled: true
      sampler: parentbased           # always | ratio | parentbased (default)
      ratio: 0.1                     # 0..1; used by ratio, and by parentbased for new roots
      headerAllowList: [x-request-id]   # request headers to record as attributes (optional)
    metrics:
      enabled: true
      intervalMs: 60000
```

Every key is optional. A value in the file wins over the matching `OTEL_*` variable, which wins over the default:

| Setting | Environment default |
| --- | --- |
| `otlp.endpoint` | `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`, `OTEL_EXPORTER_OTLP_METRICS_ENDPOINT` |
| `otlp.protocol`, `otlp.timeoutMs`, `otlp.insecure` | `OTEL_EXPORTER_OTLP_PROTOCOL` (`grpc`, `http/protobuf`), `_TIMEOUT`, `_INSECURE` |
| `otlp.headersEnv` | `OTEL_EXPORTER_OTLP_HEADERS` |
| `traces.enabled`, `metrics.enabled` | `OTEL_TRACES_EXPORTER=otlp`, `OTEL_METRICS_EXPORTER=otlp` |
| `traces.sampler`, `traces.ratio` | `OTEL_TRACES_SAMPLER` (`always_on`, `always_off`, `traceidratio`, `parentbased_*`), `OTEL_TRACES_SAMPLER_ARG` |
| `metrics.intervalMs` | `OTEL_METRIC_EXPORT_INTERVAL` |
| `serviceName`, `resourceAttributes` | `OTEL_SERVICE_NAME`, `OTEL_RESOURCE_ATTRIBUTES` |
| queue size, batch size, delay | `OTEL_BSP_MAX_QUEUE_SIZE`, `OTEL_BSP_MAX_EXPORT_BATCH_SIZE`, `OTEL_BSP_SCHEDULE_DELAY`, `OTEL_BSP_EXPORT_TIMEOUT` |

`OTEL_SDK_DISABLED=true` turns everything off. With the HTTP protocol, `/v1/traces` and `/v1/metrics` are appended to a general endpoint; a signal-specific `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` or `_METRICS_ENDPOINT` is used as written. The startup banner prints the endpoints, never the header values.

**Spans.** Each proxied request produces a tree on the `Titanium.Web.Proxy` activity source:

| Span | Kind | Attributes |
| --- | --- | --- |
| `twp.proxy.request` | server | `http.request.method`, `url.path` (no query), `url.scheme`, `server.address`, `server.port`, `network.protocol.name`, `network.protocol.version`, `http.response.status_code`, `twp.route`, `twp.cluster`, `error.type` |
| `twp.proxy.upstream` | client | `server.address`, `server.port`, `http.request.method`, `http.response.status_code`, `twp.destination`, `twp.route`, `twp.cluster`; a `twp.retry` event per retry with `twp.retry.attempt`, `twp.retry.reason` (`status` or `timeout`), `http.response.status_code`, `twp.destination` |
| `twp.extauth` | client | `twp.extauth.allowed`, `http.response.status_code` |

A server span is an error for a `5xx` status or a proxy error; an upstream span is an error from `400` up. The sampler runs when the server span starts, so a trace that is not sampled costs no attributes and no export.

**Context.** A valid incoming `traceparent` (and `tracestate`) is the parent of the server span; a missing or malformed one starts a new root that the sampler decides on. The upstream request carries a `traceparent` for the upstream span, so two proxies in a chain, and the origin behind them, join one trace. The sampled flag follows the decision, so an unsampled trace is propagated with flag `00`. `baggage` passes through unchanged, and the external authorization sub-request gets the context as well. The JSON access log gains a `traceId` field (see [Access log](#access-log-server-accesslog)).

**Privacy.** The query string, cookies, credentials, and bodies are never recorded. `traces.headerAllowList` adds `http.request.header.<name>` attributes for the names you list, and refuses `authorization`, `proxy-authorization`, `cookie`, `set-cookie`, `proxy-authenticate`, `www-authenticate`, `x-api-key`, `x-auth-token`, `x-csrf-token`, and `x-forwarded-client-cert` whatever the list says.

**Failure.** Export runs on a background thread behind a bounded queue (2048 spans by default). A collector that is down, slow, or refusing never delays a request: spans that cannot be queued or delivered are dropped and counted in `twp.telemetry.dropped{reason}` (`queue_full` or `export_failed`) on the `Titanium.Web.Proxy.Telemetry` meter. On shutdown the CLI flushes for up to five seconds and moves on.

Changing `server.telemetry` needs a restart. A .NET host that embeds the library takes no OpenTelemetry dependency from it: set `ProxyServer.TracingEnabled` and `PropagateTraceContext`, then attach an SDK with `AddSource("Titanium.Web.Proxy")`.

### Secret references

A sensitive setting is one of three forms: the literal, a `...Env` sibling that names an environment variable, or a `...File` sibling that names a file (for example a mounted Kubernetes Secret). Set at most one; setting two is a configuration error. There is no `${VAR}` interpolation anywhere else in the file: `${HOME}` in a literal stays the text `${HOME}`.

| Setting | Env sibling | File sibling |
| --- | --- | --- |
| `plus.controlPlane.sharedSecret` | `sharedSecretEnv` | `sharedSecretFile` |
| `plus.controlPlane.dashboardViewerSecret` | `dashboardViewerSecretEnv` | `dashboardViewerSecretFile` |
| `plus.options` `security.apiKeys` | `security.apiKeysEnv` | `security.apiKeysFile` |
| `plus.options` `security.basicUsers` | `security.basicUsersEnv` | `security.basicUsersFile` |
| `plus.options` `state.redis` | `state.redisEnv` | `state.redisFile` |
| `plus.options` `discovery.consulToken` | `discovery.consulTokenEnv` | `discovery.consulTokenFile` |
| `server.admin.authToken` | `authTokenEnv` | `authTokenFile` |

```yaml twp
server:
  admin:
    enabled: true
    authTokenFile: /etc/titanium/secret/admin-token
plus:
  enabled: true
  controlPlane:
    sharedSecretEnv: TITANIUM_CONTROL_SECRET
  options:
    security.apiKeysFile: /etc/titanium/secret/api-keys   # one key per line is fine
```

A trailing newline in a file is dropped. For `security.apiKeys` and `security.basicUsers` a file may hold one entry per line. Relative paths resolve against the config directory. A reference that is unset, empty, or unreadable stops start-up (and fails a reload, which keeps the running config) with a message that names the setting and the variable or path, never the value. The CLI masks resolved values in its console output. Rotating `server.admin` token files takes effect on reload; Plus options are read at start-up, so changing them needs a restart.

## Routes & clusters

```json
{
  "schemaVersion": "7.1",
  "listeners": [
    { "host": "127.0.0.1", "port": 8000, "decryptSsl": false }
  ],
  "routes": [
    {
      "id": "r1",
      "clusterId": "c1",
      "order": 1,
      "match": { "path": "/", "pathKind": "Prefix" }
    }
  ],
  "clusters": [
    {
      "id": "c1",
      "algorithm": "RoundRobin",
      "destinations": [
        { "id": "d1", "address": "127.0.0.1", "port": 8080 }
      ]
    }
  ]
}
```

Match fields typically include host, path (`Exact` / `Prefix` / `Template`), method, headers, and query. `queryParameters` is an optional list of `name` and `value` entries (add `kind: Regex` to match the whole decoded value with a regular expression); every entry must match, and leaving it unset costs nothing per request. `headerMatches` works the same way for request headers: a list of `name` and `value` entries, `kind: Regex` for a whole-value regular expression (the name is case-insensitive, the value is case-sensitive), every entry must match, and leaving it unset costs nothing per request. A `headerMatches` regular expression that uses lookahead, a backreference, or an unbalanced parenthesis is a validation error. A lower `order` wins. Equal `order` is resolved by specificity (exact over segment prefix over prefix, then a longer path, then host, method, and header or query constraints) and then by file order. `segmentPrefix` does not match a longer segment (`/api` does not match `/apiary`). `regex` paths are compiled once. Host lists accept `*.example.com`. Matching uses the path the origin sees: dot segments are removed and unreserved percent-escapes are decoded; other escapes stay encoded. Cluster algorithms include RoundRobin, Random, LeastRequests, and LeastTime; destinations support weight and sticky cookie/header. Destination ids must be unique across clusters. When a route matches and no destination is eligible, the proxy answers 503 with `Retry-After: 1` instead of forwarding to the request host. Passive health, when left unset, treats 502, 503, and 504 as destination failures and treats other statuses, including 500, as success. After `reactivateAfterSeconds` an ejected destination receives one trial; a successful trial restores it. `healthCheck.passive.maxEjectionPercent` stops ejecting once that share of the cluster is already out. `healthCheck.active` probes on a background timer and only restores destinations that probe marked unhealthy (Plus: needs `plus.enabled`; prefer `plus.options resilience.activeHealth`). `retry.attempts` fails a connect over to the next destination for idempotent methods; set `retryNonIdempotent` to allow a buffered POST. `maxConcurrentRequests`, `priority`, and `backup` limit and order the pool. A destination or cluster `slowStartSeconds` ramps weight from 10 percent. `queue` waits briefly when every destination is at its cap. Dispose `ClusterManager` on shutdown so active probes stop. These knobs leave the single-destination fast path unchanged while they are unset. A single route with a host, path, method, header, or query constraint on a ForwardHost listener is enforced for GET and HEAD too and leaves terminate-lite; a catch-all single route (no path, or prefix `/`, and no other constraint) is unchanged. `useDestinationHost`, or passive health with `enabled` not false, also leaves terminate-lite. `server.forwardedHeaders` is off until an action other than Off is set. A peer outside `trustedProxies` cannot append to an inbound X-Forwarded-* value. Setting any forwarded action leaves terminate-lite. A route `policies` list can require a header, check an API key, cap the request body, answer a CORS preflight, or apply a rate, connection, or address limit before a destination is chosen. JWT and distributed rate limits stay in Titanium Plus. An empty policy list leaves terminate-lite alone. An `extAuth` policy asks an external service whether to proceed. It sends a bodyless subrequest to `url` (`method` defaults to GET) that carries the `sendHeaders` (default Authorization and Cookie) plus `X-Original-Method`, `X-Original-Uri`, `X-Original-Host`, and `X-Forwarded-For`. Any 2xx lets the request through, and the headers named in `copyResponseHeaders` replace the same-named client headers before the origin sees them. Any other status is answered to the client with that status, a body of at most 64 KiB, and only the `denyResponseHeaders` (default Location, Set-Cookie, WWW-Authenticate, Content-Type). Redirects are relayed, never followed. A timeout (`timeoutMilliseconds`, default 2000, 1 to 60000), a connection error, or a 5xx answers 503 unless `failOpen` is true, in which case the request proceeds and `twp.extauth.requests` counts `error_open`. `cacheSeconds` (default 0) keeps a 2xx verdict for the same method, host, path, and `sendHeaders` values, bounded by `cacheMaxEntries` (default 10000, oldest evicted first). A subrequest carrying `X-Titanium-ExtAuth: 1` is refused with 508 so two proxies cannot loop. A route that lists an `extAuth` policy leaves terminate-lite; routes without one are unchanged. Each request that misses the cache waits for one extra round trip to the service, so keep it on the same host or network and use `cacheSeconds` where a short-lived verdict is acceptable. The `twp-cli-extauth-http1` arm of the load probe measures that cost against an allowing service; re-measure on your own hardware before relying on a number. A route `clusters` list splits traffic by weight. `redirect.httpToHttps` upgrades a cleartext redirect. `redirect.replacePrefixFrom` with `redirect.replacePrefixTo` swaps a leading path prefix on a segment boundary and keeps the rest and the query; an explicit `redirect.path` wins. With `redirect.useRequestHost` and no `redirect.host`, the `Location` is built from the host the client sent; the request port is kept only when neither `redirect.scheme` nor `redirect.port` is set (and `httpToHttps` did not upgrade), and a `Host` that is not a plain name or address, or an absolute-form request target, gets a relative `Location`. `errorPages` replaces the body of a generated status. `sessionAffinity` pins an opaque cookie. `hashKey` feeds consistent hashing. Listener `passthrough` copies TCP bytes, and `acceptProxyProtocol` reads a PROXY preamble. When any cluster uses `LeastTime`, the CLI automatically enables request timing capture so latency EWMA can drive selection.

`retry` also replays a gateway answer onto another destination before anything reaches the client. `attempts` bounds the replays, `statusCodes` replaces the default 502, 503, and 504 (429 and 500-599 are accepted), and `perTryTimeoutMilliseconds` ends a slow try as a 504 on every try but the last. `backoffMilliseconds` doubles per replay up to `maxBackoffMilliseconds`, with `jitterPercent` added. `honorRetryAfter` takes a delta-seconds `Retry-After` instead, capped the same way. `budgetPercent` limits replays in flight for a cluster to that share of its in-flight requests, never below `budgetMinConcurrent`, and refused replays count in `twp.proxy.status.retries_refused`. HTTP/2 origins also replay a request whose body was fully buffered. See [Protocol support](https://github.com/justcoding121/titanium-web-proxy/wiki/Protocol-Support) for the paths that retry.

A `rateLimit` policy counts requests per key and answers 429 with `Retry-After` (whole seconds until the window ends or a token is back) when the limit is spent. `key` picks what is counted: `client` (default, the socket address), `forwardedClient` (the rightmost `X-Forwarded-For` entry that is not in `server.forwardedHeaders.trustedProxies`, used only when the peer itself is trusted, otherwise the socket address), `header:<Name>`, `cookie:<Name>`, or `route`. A header or cookie value is stored as a 16-byte SHA-256 prefix, and a request without it is counted by client address. `algorithm` is `fixedWindow` (default, `limit` requests per `windowSeconds`) or `tokenBucket` (refills `limit` tokens per `windowSeconds` up to `burst`, which defaults to `limit`). `maxKeys` (1000 to 10000000, default 100000) bounds the counters kept per policy: when full, expired counters are dropped, and any further new key shares one overflow counter, so a client that rotates header values cannot grow memory or dodge the limit. `emitHeaders` (default false) adds `RateLimit-Limit`, `RateLimit-Remaining`, and `RateLimit-Reset` to the 429. With the default keys and algorithm, counting is unchanged. The default `scope` is `node`: counters stay in process memory per proxy instance.

### Connection limit (route policy `connectionLimit`) {#connection-limit}

A `connectionLimit` policy caps how many requests may hold a slot at once and answers `503` when the limit is spent. The slot is released when the request ends. Unset `key` means one counter for the whole policy. `key` may be `client` (the socket address), `forwardedClient` (same resolution as rate limit), or `route` (one counter per route id). `header:` and `cookie:` keys are rejected when the config loads. A route that lists a connection limit leaves terminate-lite.

### HTTPS redirect (route policy `httpsRedirect`) {#https-redirect}

An `httpsRedirect` policy redirects a cleartext request to https and leaves an https request alone. A peer in `server.forwardedHeaders.trustedProxies` that sends `X-Forwarded-Proto: https` is treated as already secure. `port` (1-65535) is written on the `Location` when it is not 443; omit it for the default. `redirectStatus` is 301, 302, 307, or 308 (default 308). A request whose `Host` cannot be used in a `Location` answers `400`.

```yaml twp-fragment
policies:
  - name: force-https
    kind: httpsRedirect
    redirectStatus: 308
routes:
  - id: app
    clusterId: web
    match: { path: /, pathKind: Prefix }
    policies: [force-https]
```

### Redirects {#redirects}

A route `redirect` answers without an upstream. `status` must be a 3xx code. `path` sets the path (and may include a query that `preserveQuery` can re-append). `replacePrefixFrom` with `replacePrefixTo` swaps a leading path segment prefix and keeps the rest; empty means the root; neither may be set together with `path`, and `replacePrefixTo` needs `replacePrefixFrom`. `httpToHttps` upgrades a cleartext redirect. With `useRequestHost` and no `host`, the absolute `Location` is built from the host the client sent; the request port is kept only when neither `scheme` nor `port` is set (and `httpToHttps` did not upgrade). An absolute-form request target or a host that is not a plain name or address falls back to a relative `Location`.

### Geo (route policy `geo`) {#geo-route-policy-geo}

A route can allow or deny clients by country using an operator-supplied MaxMind DB (MMDB) country database. This is a Plus feature: set `plus.enabled: true`, set `server.geoIpDatabasePath` to the file path, then attach a `geo` policy to the route. `titanium test` rejects a geo policy or database path without Plus. The policy reuses the same `allow` and `deny` fields as `ipAllowDeny`, but values are comma-separated two-letter ISO 3166-1 country codes (for example `US, CA, GB`).

```yaml twp-fragment
server:
  geoIpDatabasePath: /etc/titanium/GeoLite2-Country.mmdb
policies:
  - name: us-only
    kind: geo
    allow: US
routes:
  - id: app
    clusterId: web
    match: { path: /, pathKind: Prefix }
    policies: [us-only]
```

When the country is unknown (private address, missing from the database, or no resolver at runtime), an **allow** list denies the request (`403`); a **deny-only** list lets it through. Titanium does not ship a GeoIP database. You are responsible for the database license. On config reload, the CLI swaps in a new MMDB when the path or file timestamp changes and keeps the previous reader for 30 seconds so in-flight lookups finish.

Library hosts set `ReverseProxyOptions.GeoIpResolver` to any `IGeoIpResolver` implementation (the CLI uses MaxMind.Db when `geoIpDatabasePath` is configured).

### Fleet rate limit {#fleet-rate-limit}

Set `scope: fleet` on a `rateLimit` policy (requires `plus.enabled: true`) to share one token bucket across instances through Redis (`plus.options` `state.redis`, or `state.mode` / `state.redis` as for the older per-IP window). `titanium test` rejects fleet scope without Plus. Each node keeps a small local reserve and refills it with a background lease; the request path never awaits Redis. Overshoot across N nodes is bounded by `limit + burst + N * leaseSize` (a node may hold an unused lease). Lease size shrinks toward 1 when `limit` is small, so a single node cannot drain a low fleet budget — accuracy at low limits prefers smaller leases over perfect fairness. When Redis is down or the store is not started, `fleetFailMode` applies: `local` (default) falls back to a per-node bucket at `limit * localShare` (default `0.25`), `open` allows traffic, and `closed` answers 429. `fleetFailMode` and `localShare` are valid only with `scope: fleet`.

```yaml twp
policies:
  - name: api
    kind: rateLimit
    key: client
    algorithm: tokenBucket
    limit: 1000
    windowSeconds: 60
    burst: 1000
    scope: fleet
    fleetFailMode: local
    localShare: 0.25
plus:
  enabled: true
  options:
    state.redis: "localhost:6379"
```

A route `mirror` sends a copy of matching requests to another cluster and discards the answer. `samplePercent` (0-100, default 100) picks the share, `maxBodyBytes` (default 64 KiB, at most 1 MiB) is the largest body copied and larger bodies are skipped, and `maxConcurrency` (1-16, default 2) bounds the sends in flight. Each mirror route has its own queue and workers, so a slow mirror cannot starve another route. A request line or header that contains a control character is not mirrored. `server.forwardedHeaders.trustedProxies` takes addresses and CIDR prefixes for IPv4 and IPv6; an entry that does not parse fails validation, and an IPv4-mapped client address is written as IPv4. Active health probes run concurrently, probe unix-socket destinations by connecting, and bracket IPv6 hosts.

Optional `limits` on a route overrides that session only: `requestTimeoutSeconds`, `idleTimeoutSeconds`, `maxBufferedBodyBytes`, `maxWebSocketFramePayloadBytes`. Omit it and the server limits apply. Full key list: [Limits and escape hatches](/docs/limits).

### Upstream TLS

Optional `clusters[].httpClient` settings control how the proxy authenticates to a cluster's HTTPS destinations. Every field is off by default. A cluster that sets none of them keeps the machine trust store, the origin host as the TLS name, and the shared connection pool.

```json
{
  "schemaVersion": "7.1",
  "clusters": [
    {
      "id": "payments",
      "destinations": [
        { "id": "p1", "address": "10.0.0.5", "port": 8443, "useHttps": true }
      ],
      "httpClient": {
        "clientCertificatePath": "/etc/titanium/payments-client.crt",
        "clientCertificateKeyPath": "/etc/titanium/payments-client.key",
        "caBundlePath": "/etc/titanium/payments-ca.pem",
        "serverName": "payments.internal",
        "verifyHostname": true
      }
    }
  ]
}
```

Keep `schemaVersion` (or another native section) in the JSON file. A bare listeners, routes, and clusters document is read by the reverse-proxy subset, which has no `httpClient`.

| Key | Effect |
|-----|--------|
| `clientCertificatePath`, `clientCertificateKeyPath` | Client certificate for mutual TLS. Give a PEM certificate and its PEM key together. For a PFX or PKCS#12 file, set only `clientCertificatePath`. |
| `clientCertificatePasswordEnv` | Name of the environment variable that holds the PFX password, or the password of an encrypted PEM key. The password never appears in the file. |
| `caBundlePath` | PEM or CRT trust anchors for this cluster. They replace the machine store, so a public CA is not trusted unless the bundle lists it. |
| `serverName` | Sent as TLS SNI and checked against the origin certificate. The HTTP `Host` header is not changed. |
| `verifyHostname` | Default `true`. `false` tolerates only a certificate name mismatch. Chain, expiry, and revocation errors still fail. |
| `acceptAnyServerCertificate` | Skips certificate validation for this cluster on HTTP/1.1, HTTP/2, and HTTP/3. |

The files are read once when the configuration loads or reloads, never per request, and their content is part of the connection pool key, so two clusters with different identities never share a socket. Rotating a file takes effect on the next `titanium reload`. A missing, unreadable, or unparsable file is a validation error at load time; if it breaks later the cluster answers 502 and logs the cause once. It never falls back to the machine store or an anonymous handshake. Active health probes to an HTTPS destination use the same certificate, CA bundle, and server name. A route `mirror` ignores these settings and uses the machine trust store, so a mirror cluster that needs a private CA fails its best-effort copy.

### Route transforms

Optional `transforms` on a route rewrite the upstream request (and can stage response header changes). Empty/absent transforms keep the reverse fast path. Supported kinds:

| Kind | Parameters | Effect |
|------|------------|--------|
| `PathRemovePrefix` | `prefix` | Strip a path prefix |
| `PathPrefix` | `prefix` | Prepend a path prefix |
| `QueryValueSet` | `name`, `value` | Set or replace a query parameter |
| `RequestHeaderSet` | `name`, `value` | Set a request header |
| `RequestHeaderRemove` | `name` | Remove a request header |
| `ResponseHeaderSet` | `name`, `value` | Set a response header after the origin responds |
| `ResponseHeaderRemove` | `name` | Remove a response header after the origin responds |

```json
"transforms": [
  { "kind": "PathPrefix", "parameters": { "prefix": "/gw" } },
  { "kind": "QueryValueSet", "parameters": { "name": "env", "value": "lab" } },
  { "kind": "RequestHeaderSet", "parameters": { "name": "X-Edge", "value": "1" } }
]
```

### gRPC-Web (route `grpcWeb`)

Off by default. A route with `grpcWeb: true` lets a browser gRPC-Web client reach a native gRPC (HTTP/2) origin:

```yaml twp-fragment
routes:
  - id: api
    clusterId: grpc-backend
    grpcWeb: true
```

On a matching `POST` the proxy rewrites `application/grpc-web` or `application/grpc-web+proto` to `application/grpc` and adds `te: trailers`. It answers with the client's own media type, relays each length-prefixed message as the origin sends it, and appends the origin trailers (`grpc-status`, `grpc-message`, and any others) as one final frame whose flag byte is `0x80`. A trailers-only reply (status in the headers, no body) becomes that same final frame. An origin reply that is not `application/grpc` (a 404 page, say) is left alone.

v1 limits:

- Unary and server-streaming calls, binary only. `application/grpc-web-text` is not translated and passes through unchanged. `titanium test` warns when a route sets `grpcWeb`.
- The origin must speak HTTP/2. The route is served on the HTTP/2-to-HTTP/2 dispatch path. A route with `grpcWeb` is never treated as forward-host equivalent, so the native frame relay is not used for it. The flag cannot be combined with `redirect` or `directResponse`.
- An HTTP/1.1 browser connection reaches an HTTP/2 origin only where the HTTP/1.1-to-HTTP/2 bridge is enabled (the library's `UpstreamHttpProtocol` and `AllowHttpProtocolTranslation`, set in `BeforeSslAuthenticate`). `titanium run` does not set that for you.
- The response is rebuilt as one body for a known-length reply and streamed for a streaming reply. Trailers reach the browser only as that final frame; the trailers are also copied into response headers so a client that reads headers can see `grpc-status`.

**CORS.** Browsers send a preflight `OPTIONS` before a gRPC-Web call. Answer it with a `cors` policy attached to the route, and list the gRPC-Web request headers in `headerName`:

```yaml twp-fragment
policies:
  - name: grpc-web-cors
    kind: cors
    origins: https://app.example.com
    methods: POST, OPTIONS
    headerName: content-type, x-grpc-web, x-user-agent, grpc-timeout
    allowCredentials: true
    exposeHeaders: grpc-status, grpc-message
    maxAgeSeconds: 600
routes:
  - id: api
    clusterId: grpc-backend
    grpcWeb: true
    policies: [grpc-web-cors]
```

A preflight is `OPTIONS` with both `Origin` and `Access-Control-Request-Method`. Any other `OPTIONS` is forwarded to the origin. A listed origin is echoed with `Vary: Origin`. `origins: "*"` sends `*`. An origin that is not listed gets `204` and `Vary`, and no `Access-Control-Allow-*` header. `allowCredentials: true` adds `Access-Control-Allow-Credentials` and, when `headerName` is omitted, reflects `Access-Control-Request-Headers` instead of sending `*`. `allowCredentials: true` with `origins: "*"` or no origin list is rejected when the config loads. `maxAgeSeconds` must be 0-86400 and is sent as `Access-Control-Max-Age`.

On the actual response, a `ResponseCors` transform with the same `origins` writes `Access-Control-Allow-Origin`. Its `allowCredentials` and `exposeHeaders` parameters write `Access-Control-Allow-Credentials` and `Access-Control-Expose-Headers`. Credentials are not written when the transform's origins are `*`.

A reply the proxy generates itself on a route that lists `cors` (a policy denial, redirect, direct response, or bad gateway) carries the same allow-origin, credentials, expose-headers, and `Vary: Origin` when the list is not `*`. A real preflight is not refused by an `apiKey` or `requireHeader` policy listed earlier. `ipAllowDeny`, `rateLimit`, and `geo` still apply to that preflight. `extAuth` and `oidc` are session-path policies and are unchanged.

An origin list may also contain `https://*.example.com` (one host label, optional port) or `regex:` followed by a whole-value pattern. A match echoes the request `Origin`; it is never rewritten to `*`. `allowCredentials: true` is rejected with `*` and is allowed with a wildcard or `regex:` entry, which will echo whichever origin matched. An `Origin` longer than 256 characters, containing a control character, or equal to `null` does not match a wildcard or `regex:` entry (`null` matches only an exact `null` entry). `allowPrivateNetwork: true` adds `Access-Control-Allow-Private-Network: true` on a preflight that asked for it and whose origin is allowed. Ingress annotations accept the wildcard form and do not accept `regex:`.

A plain `OPTIONS` that used to be answered locally now reaches the origin, and an unlisted origin no longer receives another origin's allow header.

### Login (route policy `oidc`, Plus)

A route can require an OpenID Connect sign-in by listing an `oidc` policy. The proxy runs the authorization-code flow with PKCE against your identity provider, keeps the person signed in with an AES-256-GCM encrypted cookie, can renew the session quietly, and passes chosen claims to the origin as headers (client-sent copies of those headers are removed). It needs `plus.enabled: true`, and a route that lists it always uses the full session path.

```yaml twp-fragment
plus:
  enabled: true
policies:
  - name: login
    kind: oidc
    issuer: https://idp.example.com/realms/main
    clientId: titanium
    clientSecretEnv: OIDC_CLIENT_SECRET
    cookieSecretEnv: OIDC_COOKIE_KEY
    allowedEmailDomains: [example.com]
    passClaims: { email: X-User-Email }
routes:
  - id: app
    clusterId: web
    match: { path: /, pathKind: Prefix }
    policies: [login]
```

`cookieSecretEnv` or `cookieSecretFile` holds 32 bytes (64 hex digits or base64); list a second key to rotate. `titanium test` rejects a missing issuer, client, or cookie key, a path that is not a single-slash path, a session lifetime outside 60 to 2592000 seconds, and a `passClaims` header such as `Authorization` or `Cookie`. Fields, the flow, and the limits are in [Plus](/docs/plus#login-with-openid-connect-oidc-policy).

### Request screening (route policy `waf`, Plus)

With `plus.options` `waf.enabled: "true"`, Titanium Plus screens requests by signature in `detect` mode (log and count, never refuse) unless you choose otherwise. A route can override the global WAF settings by listing a `waf` policy. The route that matches the request supplies the policy, and every field is optional.

```yaml twp-fragment
plus:
  enabled: true
  options:
    waf.enabled: "true"
policies:
  - name: checkout-strict
    kind: waf
    mode: block              # off | detect | block
    paranoiaLevel: 2         # 1-3
    blockThreshold: 5        # 1-1000
    disabledRules: [TW-SQLI-008]
    exclusions: ["sqli@query:search", "*@header:Referer"]
routes:
  - id: checkout
    clusterId: shop
    match: { path: /checkout, pathKind: Prefix }
    policies: [checkout-strict]
```

`exclusions` entries are `rule[@target]`: the rule is an id, a category, or `*`, and the target is `path`, `query[:name]`, `header[:Name]`, `cookie[:name]`, or `body[:field]`. `titanium test -c twp.yaml` rejects an unknown mode, a paranoia level or threshold out of range, an empty `disabledRules` entry, a malformed exclusion, and a `waf` policy without `plus.enabled` and `waf.enabled`. Screening reads headers, cookies, and small bodies, so requests use the full session path rather than terminate-lite. The rule pack, scoring, custom rules, and limits are in [Plus](/docs/plus#web-application-firewall-waf).

## Plugins

`plugins` lists .NET assemblies (`name`, `assembly`, optional `typeName`, `settings`, `failMode`, `timeoutMs`) that a route runs through `routes[].middleware: [name]`. Each plugin loads into its own collectible load context, runs behind a timeout and an exception wall (`failMode: closed` answers 503, `open` continues), and is unloaded when the configuration reloads. A route that names no plugin pays nothing, and only a config in which a route names one leaves terminate-lite. Metrics are `twp.plugin.duration` and `twp.plugin.errors`. See [Per-route plugins](/docs/plugins).

## Static files

```yaml twp
staticFiles:
  root: "./www"
  enableGzip: true
  enableBrotli: false
```

## Certificates / ACME

Automatic Certificate Management Environment (**ACME**) can obtain Let’s Encrypt (or other directory) certificates for public listeners:

```yaml twp
certificates:
  certificatePath: "./certs/fullchain.pem"
  privateKeyPath: "./certs/privkey.pem"
  acmeEmail: "ops@example.com"
  acmeDomain: "app.example.com"
  acmeDirectory: "https://acme-v02.api.letsencrypt.org/directory"
```

Use real paths and emails in your environment. Do not commit private keys. MITM engine knobs are under `server.certificateManager`; this section is for listener leaf PEM/PFX and ACME.

**Expiry and renewal.** On load and when certificate files change on disk, the CLI warns when a served certificate has 30 days or less remaining and errors when it has already expired (the listener still starts so you can recover). When `acmeDirectory` is set, a restart does not re-issue if the existing certificate still has more than 30 days left. A background loop checks about every 12 hours and renews within that 30-day window, then hot-swaps the leaf without a process restart. On renewal failure the current certificate keeps serving and the loop backs off.

**Inspection root.** `server.certificateManager.rootCertificateValidDays` (default `3650`) is the lifetime of a newly minted decrypt root CA. Leaf certificates stay at `certificateValidDays` (default `396`) and never outlive the root. The CLI and Inspector warn when the root has 30 days or less left; an expired root is replaced and must be trusted again before decrypt works.

## Logging

```yaml twp
logging:
  enabled: true
  minimumLevel: "Error"   # Error shows limit rejections. Use Debug, or titanium run -v, for Observe lines.
  enableConsole: true
  enableConsoleColors: true
  enableFile: false
  filePath: null
  maxFileSizeBytes: null
  maxRolledFiles: null
  queueCapacity: null
```

## Plus

```yaml twp
plus:
  enabled: true
  controlPlane:
    host: "127.0.0.1"
    port: 9080
    sharedSecret: "<shared-secret>"
  options:
    cache.enable: "true"
```

Common `plus.options` keys (string values): see the table on [Plus](/docs/plus) (`discovery.*`, `security.*`, `waf.*`, `state.*`, `resilience.*`, `cache.enable`, `grpc.transcode.*`). Enabling `grpc.transcode.enabled` forces the HTTP session interception path — see [gRPC-JSON transcoding](/docs/grpc-json-transcoding). Engine settings belong in `server:`, not `plus.options`.

### Response cache

`cache.enable: "true"` (with `plus.enabled: true`) adds an in-memory shared HTTP cache (an RFC 9111 subset) to the reverse-proxy middleware chain. `titanium test` rejects `cache.enable` without Plus. It adds no `BeforeResponse` or `AfterResponse` subscription, so a route stays on terminate-lite, and a cache hit never reaches the origin. With `cache.enable` unset, the cache costs nothing per request.

| Key (`plus.options`) | Default | Meaning |
| --- | --- | --- |
| `cache.maxBytes` | 64 MiB | Total budget for all entries, headers included. The least recently used entries are evicted first. |
| `cache.maxEntryBytes` | 1 MiB | Largest body stored for one response. A larger body, or a chunked body that grows past it, streams through uncached. |
| `cache.defaultTtlSeconds` | 0 (off) | Freshness for a cacheable response that carries no freshness information of its own. |
| `cache.heuristicFreshness` | false | For a response with `Last-Modified` and no explicit freshness, treat 10 percent of its age as fresh, capped at 24 hours. |
| `cache.exposeHeaders` | false | Add `X-Cache` (`HIT`, `STALE`, `REVALIDATED`) and `Age` to answers the cache took part in. |
| `cache.collapse` | true | Concurrent misses for one key wait behind one origin fetch. |
| `cache.collapse.maxWaiters` | 256 | Requests that may wait behind one fetch. The rest fetch on their own. |
| `cache.collapse.timeoutMs` | 5000 | How long a waiter waits before it fetches on its own. |
| `cache.staleRetentionSeconds` | 300 | How long an expired entry with a validator (`ETag` or `Last-Modified`) is kept for conditional revalidation. |

A value that is out of range or not a number is reported once at startup and replaced by its default. Purge by exact key or by prefix through the control plane (`/v1/cache/purge`).

| Behavior | What happens |
| --- | --- |
| Freshness | `s-maxage`, then `max-age`, then `Expires` minus `Date`. `Age` from the origin counts against the lifetime. Heuristic freshness only when enabled and only with `Last-Modified`. |
| Stored statuses | 200, 203, 204, 300, 301, 308, 404, 405, 410, 414, 501 to a `GET`. |
| Never stored | Responses with `Set-Cookie`, `Cache-Control: private`, `no-store` or `no-cache`, `Vary: *`, a `Vary` naming more than 8 headers, partial content, or no freshness at all. |
| Requests that skip the cache | Any method other than `GET` and `HEAD`; a request with `Range`, `If-Range`, `If-Match`, `If-Unmodified-Since`, `Authorization`, `Cookie` or `Cache-Control: no-store`; and a request whose host, path, `Accept-Encoding` or named `Vary` value holds control characters or (for the last two) is longer than 256 characters. |
| Client `Cache-Control` | `no-cache` and `max-age=0` send the request to the origin (conditionally when the entry has a validator). A `max-age` or `min-fresh` the entry cannot meet does the same. |
| Vary | The key adds a normalized `Accept-Encoding` and each named `Vary` header. A client cannot change the key in any other way. |
| `HEAD` | Answered from a stored `GET`. A `HEAD` response is never stored. |
| Compressed bodies | Stored as the origin sent them (with `Content-Encoding`) and served as stored, never compressed again. |
| Revalidation | A stale entry with a validator is revalidated with `If-None-Match` or `If-Modified-Since`. A 304 refreshes the entry and its stored headers. |
| `stale-while-revalidate` | The first request after expiry revalidates inline. Requests that arrive while it runs get the stale copy. No background fetch is started. |
| `stale-if-error` | An origin 5xx answer is replaced by the stale copy while the window allows it. A connection failure is not covered. |
| Scheme and host | `http` and `https` entries are separate, and so are hosts. |

Metrics: `twp.cache.requests` (label `result`: `hit`, `miss`, `stale`, `bypass`, `revalidated`), `twp.cache.bytes` and `twp.cache.entries`. Enabling the cache registers the bytes and entries gauges.

## Validate

```shell
titanium test -c twp.yaml
```

## Server reference

Null nested objects and null properties leave the library or profile default. Apply order: `profile` first, then overlays.

```yaml twp
server:
  profile: Balanced   # Balanced | LegacyCompatible | PublicFacing. PublicFacing sets streams to 256, idle 60s, request 120s.
  enableHttp2: true
  enableHttp3: null
  managedStack: null        # umbrella for the managed TLS and QUIC stacks. Null keeps the library default (on).
  managedTls: null          # overrides managedStack for TLS. Null inherits the umbrella, then the default.
  managedQuic: null         # overrides managedStack for QUIC. Null inherits the umbrella, then the default.
  managedStackFipsOverride: null # allows the managed stacks while FIPS mode is on. The fingerprint will not match.
  linuxTransport: Auto        # Auto | Epoll | IoUring | NetworkStream. Other operating systems keep the socket stream.
  ioUringShards: null          # 1..16. Null keeps 4, or TITANIUM_IO_URING_SHARDS when that value is in range.
  ioUringBuffers: null         # 8..4096. Null keeps 256, or TITANIUM_IO_URING_BUFFERS when that value is in range.
  enableRfc8441: false
  enableConnectTcp: false   # explicit listeners only; reverse uses listeners[].acceptConnectTcp
  enableWebTransport: false # explicit listeners only; reverse uses listeners[].acceptWebTransport
  enableQpackDynamicTable: false
  enableHttpsSvcbDnsDiscovery: null
  enable100ContinueBehaviour: false
  compatibilityMode100Continue: false
  enableWinAuth: false
  originHttpVersionPolicy: PreserveClientVersion  # or NormalizeToHttp11
  viaHeaderPseudonym: "titanium-web-proxy"
  blockPrivateNetworkDestinations: false
  blockLoopbackDestinations: false
  checkCertificateRevocation: NoCheck
  dnsServerEndPoint: "8.8.8.8:53"
  accessLog:                     # opt-in NDJSON access log (see below)
    path: "logs/access.ndjson"   # omit or null = off (zero cost)
    sampleRate: 1.0              # 0.0–1.0
  timeouts:
    connectionTimeOutSeconds: 60
    connectTimeOutSeconds: 20
    clientHeaderTimeoutSeconds: 0
    responseHeaderTimeoutSeconds: 0
    idleReadTimeoutSeconds: 0
    idleWriteTimeoutSeconds: 0
    requestTimeoutSeconds: 0
    networkFailureRetryAttempts: 1
  pooling:
    enableConnectionPool: true
    enableTcpServerConnectionPrefetch: true
    enableIpv6UnreachableSoftSkip: true
    maxCachedConnections: 128
    maxConcurrentHttp11HttpsOriginCreates: null
    maxConcurrentClientConnections: null
    noDelay: true
    clientNoDelay: null
    originNoDelay: null
    enableTcpKeepAlive: true
    tcpTimeWaitSeconds: 0
    listenerBackLog: 1024
    reuseSocket: true
    threadPoolWorkerThread: null
  limits:
    maxHeaderLineBytes: 65536
    maxHeaderCount: 256
    maxHeaderAggregateBytes: 262144
    maxEncodedBodyBytes: null
    maxDecodedBodyBytes: null
    maxDecompressionRatio: 200
    maxConcurrentClients: null
    maxConcurrentStreamsPerConnection: 1000   # PublicFacing profile uses 256
    maxPeerInitiatedIncompleteStreamResets: 100
    maxOpenHeaderBlockFrames: 128
    maxOpenHeaderBlockDurationSeconds: 10
    connectionPoolingEnabled: true
    maxCachedConnectionsPerHost: 128
    maxOriginHttp2ConnectionsPerAuthority: 4
    maxOriginQuicConnectionsPerAuthority: 4
    maxCertificateCacheEntries: 1024
    maxCertificateDiskCacheEntries: null
    maxBufferedBodyBytes: 4194304
    maxDecodedHeaderListBytes: 65536
    maxWebSocketFramePayloadBytes: 16777216
    maxHttp3FramePayloadBytes: 4194304
    maxDeferredOutboundBytesPerStream: 4210688
    maxTrailerHeaderCount: 100
    maxTrailerHeaderBlockBytes: 16384
    maxHttp2CompressedHeaderBlockBytes: 262144
    maxInterimResponses: 20
    maxAuthChallengeRounds: 3
    maxUpstreamProxyAuthenticationAttempts: 5
    maxWinAuthTokenBytes: 12288
    http2WindowUpdateTimeoutSeconds: 60
  policyModes:
    bodyBudget: Enforce
    decompressionRatio: Enforce
    headerLimits: Enforce
    admissionControl: Enforce
    http2AbuseBudget: Enforce
    webSocketFrameBudget: Enforce
    http1ReplaySafety: Observe   # PublicFacing keeps Enforce unless you set this
    allowAmbiguousFraming: false
  tls:
    supportedSslProtocols: [Tls12, Tls13]
    supportedServerSslProtocols: [None]
    minVersion: null          # Tls12 or Tls13, listeners only (see below)
    cipherSuites: null        # TlsCipherSuite names, Linux and macOS only
    ocspStapling: false       # let the server certificate context fetch an OCSP response
  upstream:
    forwardToUpstreamGateway: false
    upstreamProxyConfigurationScript: null
    httpProxy:
      hostName: "proxy.example"
      port: 8080
      proxyType: Http
      useDefaultCredentials: false
      bypassLocalhost: false
      proxyDnsRequests: false
      nextHop: null
    httpsProxy: null
    upStreamEndPoint: null
    upStreamEndPointIPv4: null
    upStreamEndPointIPv6: null
  decryptSkipHosts: []      # present ⇒ Replace tunnel-only list (omit key to keep Merge factory defaults)
  decryptOnlyHosts: []      # when non-empty, only these hosts are decrypted (Replace with skip/only)
  # enableDecryptFailureBypass, decryptFailureBypassTtlMinutes, decryptFailureBypassMaxEntries,
  # decryptFailureBypassThreshold, and proxyAuthenticationRealm are server keys. See Limits.
  systemProxyBypassHosts: null  # present ⇒ Replace OS bypass (omit ⇒ Merge identity defaults); SSO risk if removed
  proxyLoopback: true       # localhost via proxy when building SystemProxySettings from config
  certificateManager:
    certificateEngine: BouncyCastleFast
    leafCertificateKeyAlgorithm: EcdsaP256
    pfxFilePath: null
    pfxPassword: null
    overwritePfxFile: true
    certificateValidDays: 396
    certificateGraceDays: 2
    rootCertificateValidDays: 3650
    certificateCacheTimeOutMinutes: 60
    rootCertificateName: null
    rootCertificateIssuerName: null
    saveFakeCertificates: true
    disableWildCardCertificates: false
  overload:                    # opt-in pressure shedding (see below)
    enabled: false
    intervalMs: 500
    heapPercent: { elevated: 85, critical: 95 }
    threadPoolQueue: { elevated: 1000, critical: 10000 }
    actions:
      disableKeepAlive: true
      stopAccepting: true
      rejectNewRequests: true
      readyzFailsOnCritical: true
    retryAfterSeconds: 1
  hotRestart:                  # Linux only (see below)
    enabled: false
    pidFile: null              # required when enabled; its directory must exist
    handoverTimeoutSeconds: 60 # 5..3600: how long the old process drains after the handover signal
  reloadListeners: false       # true reconciles listeners on reload; xDS forces on
```

Listener-level `enableHttp2: false` still forces HTTP/2 off after `server.enableHttp2`. Listener-level `enableHttp3: false` (or `server.enableHttp3: false`) disables HTTP/3. `managedStack` sets both managed stacks. `managedTls` and `managedQuic` override it per protocol. Omit all three and the library default stays on. `titanium run --managed-stack` and `TITANIUM_MANAGED_STACK` (`1`, `true`, `0`, or `false`) override the file. The flag wins over the variable, and `0` or `false` forces the platform stacks. `clusters[].httpClient.fingerprint: chrome` asks for a browser ClientHello. That needs the managed TLS stack. The proxy reports an error when that flag is off, and it refuses the handshake while the managed ClientHello is still the built-in one. While FIPS mode is on, `Start` falls back to the platform stacks unless `managedStackFipsOverride` is true or `TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1`. A config file that sets `managedStack`, `managedTls`, or `managedQuic` to true under FIPS without that override is still rejected when the file is validated. With the override the handshake uses FIPS-approved algorithms, so a browser fingerprint will not match, and the stack is not a FIPS-validated module.

`linuxTransport` chooses the Linux socket transport for that proxy. `Auto` uses io_uring when `TITANIUM_IO_URING=1` and the kernel accepts it, the socket stream when `TITANIUM_LINUX_EPOLL=0`, and epoll otherwise. `IoUring` tries io_uring and uses epoll, then the socket stream, if the kernel refuses it. `titanium run --linux-transport` overrides the file. `ioUringShards` is 1 through 16 and `ioUringBuffers` is 8 through 4096. Leave them null to keep 4 and 256, or the matching `TITANIUM_IO_URING_SHARDS` and `TITANIUM_IO_URING_BUFFERS` values when those are in range. The settings freeze once the proxy has started. Other operating systems keep the socket stream.

HTTP interception is not a YAML knob: the CLI turns it on automatically when the config needs the session path (transforms, static files, ACME, access logs, response compression, request decompression, or gRPC-JSON). Request timing capture is not a YAML knob either: it is enabled automatically when any cluster uses `LeastTime` (and when access logs are enabled).

### Overload protection

`server.overload` is off unless `enabled: true`. A background sampler (not the request hot path) reads heap percent, thread-pool queue depth, and active connections, then advances a hysteresis state machine (`Normal` → `Elevated` → `Critical`). At elevated levels the proxy can close HTTP/1 keep-alives; at critical it can stop accepting and answer new requests with `503` plus `Retry-After`. `/healthz` stays up; while the level is critical `/readyz` answers `503` with the reason `overload_critical` when `actions.readyzFailsOnCritical` is true, and recovers when the level drops.

- A missing `heapPercent` or `threadPoolQueue` section uses the default thresholds shown above. `activeConnections` has no default and is off unless you set it. Setting a signal to `{ elevated: 0, critical: 0 }` turns it off. Validation requires `1 <= elevated < critical`, `heapPercent` values of at most 100, and `intervalMs` of 100 to 10000.
- A config reload re-applies the section on the running sampler: enabling it starts the sampler, changing thresholds swaps them (the level restarts from `Normal` and converges within one dwell), and disabling it clears every action.
- `disableKeepAlive` sends `Connection: close` on HTTP/1.1 responses that pass through the session path. The terminate-lite fast path does not run response hooks, so it is not covered; `stopAccepting` and `rejectNewRequests` still apply there.
- Observability: `twp.overload.level` (gauge, 0 to 2) and `twp.overload.actions` (counter by `action`: `disable_keep_alive`, `reject`, `stop_accepting`).
- Leave it off unless you need process-local shedding.

### Hot restart (Linux)

`server.hotRestart.enabled: true` binds every listener with `SO_REUSEPORT`, so a new process can listen on the same ports as the old one. After the new process has bound its listeners and is ready it reads `pidFile`; if that names a live process of the same program it sends `SIGUSR2`, then writes its own pid to the file. The old process closes its TCP listening sockets at once (so the kernel sends it no new connections), serves the connections it already accepted for up to `handoverTimeoutSeconds`, and exits. The new process never kills the old one, a stale or foreign pid is ignored, and two simultaneous restarts are serialized by an exclusive lock on `<pidFile>.lock`.

- Validation rejects the section on non-Linux hosts, without a `pidFile`, or with a `handoverTimeoutSeconds` outside 5 to 3600.
- UDP ports cannot be shared. A successor that finds a live previous process binds its TCP listeners at once and **defers** the HTTP/3 side of decrypting listeners, `quic`, `masque` and `udp` listeners until the old process has exited (it polls every 250 ms for up to `handoverTimeoutSeconds`). HTTP/3 and UDP traffic is therefore unavailable for that gap, and clients fall back to TCP. If the old process does not exit in time, an error is logged and those listeners stay off; the old process is never killed.
- A successor that fails before it is ready (bad config, crash) never signals the old process, which keeps serving.
- `titanium restart -c <config>` starts a new `titanium run` with the same arguments (its output goes to `<pidFile>.log`), waits until the pid file names it, and prints the outcome. It exits non-zero, with the tail of the log, if the new process dies or does not take over within `handoverTimeoutSeconds`.
- `SO_REUSEPORT` also lets a different process of the same user bind the port. That is why the feature is opt-in and the pid file is checked.
- The supervisor must tolerate two processes during the handover (systemd: start the new process as a transient unit with `systemd-run`, or use `KillMode=process`).
- A connection that sits in the old socket

### Listener TLS policy (`server.tls`)

These keys shape the handshake the proxy completes with its own clients on terminating listeners (explicit, transparent, and MASQUE). They never change origin-facing handshakes, and each one is off by default.

| Key | Effect |
|-----|--------|
| `minVersion` | `Tls12` or `Tls13` (`1.2`, `1.3`, `TLSv1.2`, and `TLSv1.3` also parse). Trims `supportedSslProtocols` for listeners and never widens it. A client that offers only older versions is refused. A `minVersion` that excludes every entry of `supportedSslProtocols` fails validation. |
| `cipherSuites` | `TlsCipherSuite` names such as `TLS_AES_256_GCM_SHA384`. Linux and macOS only: .NET has no cipher suite policy on Windows, where the list is ignored, a validation warning is printed, and the OS default applies. Leaving out every TLS 1.3 suite turns TLS 1.3 off for listeners. |
| `ocspStapling` | `true` builds server certificate contexts with `offline: false`, so .NET may fetch an OCSP response and staple it. The default builds them offline: no network use and no stapling. Only a certificate whose authority information access extension names an OCSP responder can be stapled, and the certificates the proxy mints per host have none, so this matters for a certificate you supply. Chain building may touch the network the first time a certificate is presented. |

```yaml twp
server:
  tls:
    minVersion: Tls13
    cipherSuites: [TLS_AES_256_GCM_SHA384, TLS_AES_128_GCM_SHA256]
    ocspStapling: true
```

### PROXY protocol to TCP origins (`clusters[].sendProxyProtocol`)

`none` or `v2`. A cluster that sets it replaces the passthrough listener's `sendProxyProtocol` for connections routed to that cluster: `v2` writes a PROXY protocol v2 header with the client and listener addresses before any client bytes, and `none` suppresses a header the listener would send. Leave it unset to inherit the listener. The setting applies to TCP passthrough only. Pooled HTTP origin connections are shared between clients and never carry a header, so validation warns when a cluster sets `v2` but no passthrough listener routes to it. A TCP active health probe to a `v2` cluster sends a v2 LOCAL header so an origin that insists on the preamble does not reject the probe.

```json
{
  "schemaVersion": "7.1",
  "clusters": [
    {
      "id": "tcp-web",
      "sendProxyProtocol": "v2",
      "destinations": [{ "id": "w1", "address": "10.0.0.7", "port": 8443 }]
    }
  ]
}
```

### Access log (`server.accessLog`)

Opt-in JSON Lines (NDJSON) access log written **after** each response. Bodies are never buffered for this feature.

```yaml twp
server:
  accessLog:
    path: "./logs/access.ndjson"
    sampleRate: 1.0   # 0.0–1.0; omit for 1.0
```

Each line includes `ts`, `method`, `url`, `host`, `status`, `durationMs`, and `clientIp`. A request that has a trace also carries `traceId` (see [Traces and metrics export](#traces-and-metrics-export-server-telemetry)). Omit `accessLog` (or leave `path` empty) for zero cost on the hot path.

### Response compression (`server.responseCompression`)

Opt-in compression of origin responses, buffered or streaming. Off by default and costs one null check when absent. Enabling it moves traffic onto the session path (the H1 terminate-lite shortcut is skipped).

```yaml twp
server:
  responseCompression:
    enabled: true
    mode: buffered           # buffered (default) | streaming
    algorithms: [br, gzip]   # or zstd; default is br then gzip. zstd is registered by the CLI when listed
    minBytes: 1024           # default 1024
    maxBytes: 1048576        # default 1 MiB, upper limit 1 MiB (buffered mode only)
    level: fastest           # fastest | optimal | smallestSize
    mimeTypes:               # default: text/*, application/json, application/javascript, application/xml, image/svg+xml
      - text/*
      - application/json
```

A response is compressed only when **all** of these hold:

- `Accept-Encoding` allows the algorithm (an explicit coding beats `*`; `q=0` forbids it). When the client allows several of the configured algorithms, the highest `q` wins and the order of `algorithms` breaks a tie. On an explicit-proxy listener the proxy first reduces `Accept-Encoding` to the codings it can decode, so `q` weights other than `q=0` are not seen there and `algorithms` decides.
- Status is `200` (not `206`).
- `Content-Length` is known and between `minBytes` and `maxBytes` in buffered mode. In streaming mode a known length only has to reach `minBytes`, and a chunked body (no length) is always eligible.
- The response has no `Content-Encoding`, no `Content-Range` and no `Cache-Control: no-transform`.
- The request is not `HEAD`, has no `Range`, and is not a WebSocket upgrade.
- The `Content-Type` matches `mimeTypes`. `text/event-stream` and `application/grpc*` are never compressed.

When it compresses, the proxy sets `Content-Encoding`, replaces (buffered) or removes (streaming) `Content-Length`, adds `Vary: Accept-Encoding`, and weakens a strong `ETag` (`W/"…"`). A `HEAD` response and a `304` are left alone. In buffered mode a body that would not get smaller is sent unchanged.

#### Streaming mode

`mode: streaming` compresses the origin body while it is relayed, so there is no `maxBytes` limit and the first compressed bytes reach the client before the origin has finished. This suits large downloads, long exports and slowly produced bodies.

- **Flush per upstream chunk.** The compressor is flushed after every read from the origin (a sync flush for gzip and brotli), so a chunk the origin sends is readable by the client without waiting for later data. Each flush costs a little compression ratio; that is the price of low latency.
- **Chunked output.** The response has no `Content-Length`. An HTTP/1.1 client gets `Transfer-Encoding: chunked`; an HTTP/2 client (the HTTP/2-to-HTTP/1.1 bridge) gets DATA frames.
- **Backpressure.** The write to the client is awaited before the next origin read, so a slow client holds the origin back and memory stays flat (a few tens of KiB per response), however large the body is.
- **Early abort.** When the client goes away the relay stops reading, no gzip trailer is written, and the origin connection is closed rather than reused, because its body was only partly read. A response that was being stored by the [response cache](#response-cache) is abandoned, not stored.
- **Algorithms.** gzip, brotli (`br`), and zstd. The default is brotli then gzip. List `zstd` in `algorithms` to offer it; the CLI registers that codec when the config names it. A library host that lists `zstd` must register a codec through `ContentCodecs`, or validation rejects the config.
- **Left uncompressed.** Everything in the list above, plus `text/event-stream` (server-sent events must reach the client event by event), HTTP/1.0 clients (they cannot take a chunked body), a response whose body a handler already read (`GetResponseBody` in `BeforeResponse`) or replaced, and any proxy that has a body-write hook (`OnResponseBodyWrite`), since those hooks expect the origin's plain bytes.
- **Sizes and WebAssembly.** `application/wasm` is not in the default `mimeTypes`; add it to compress `.wasm` files.

Streaming mode applies to the same paths as buffered mode (HTTP/1.1 clients and the HTTP/2-to-HTTP/1.1 bridge) and also keeps the H1 terminate-lite shortcut off.

#### BREACH and caches

Compressing a response that mixes a secret (a CSRF token, a session identifier) with attacker-chosen text, over TLS, leaks the secret through the compressed size (BREACH). Compression is therefore off by default and applies to every response whose type matches `mimeTypes`. Exclude such pages with `compression: off` on their route, or narrow `mimeTypes`, and use per-request token masking at the origin.

The [response cache](#response-cache) keys each entry on the client's normalized `Accept-Encoding` as well as on the `Vary` headers the response names, so a gzip client and an identity client never share an entry. The cache decision is made before the response is compressed: it stores the origin's representation, and a cache hit is served as stored, not compressed again. A response that streaming compression rewrote carries `Vary: Accept-Encoding`, so downstream caches also keep the variants apart.

A route opts out with `compression: off`:

```yaml twp-fragment
routes:
  - id: downloads
    clusterId: files
    compression: off
```

Both modes apply to HTTP/1.1 responses and to the HTTP/2-to-HTTP/1.1 bridge only. They are not applied on HTTP/2-to-HTTP/2, HTTP/3, or HTTP/1.1-to-HTTP/2 paths; `titanium test` warns about that.

### Request decompression (`server.requestDecompression`)

Opt-in, bounded decompression of request bodies. A request with `Content-Encoding: gzip` or `br` is decompressed before it is sent to the origin, so the origin (and a body-aware policy) sees plain bytes: the `Content-Encoding` header is removed and `Content-Length` is set to the decompressed size. Off by default and costs one null check when absent. Enabling it moves traffic onto the session path (the H1 terminate-lite shortcut is skipped).

```yaml twp
server:
  requestDecompression:
    enabled: true
    maxDecompressedBytes: 10485760   # default 10 MiB, upper limit 64 MiB
    maxRatio: 100                    # default 100, upper limit 10000
```

Both the compressed and the decompressed body are held in memory, so two limits stop a zip bomb while decompressing, before the origin sees a byte:

- `maxDecompressedBytes` is the most decompressed bytes a request may produce. The compressed body is read under the same limit.
- `maxRatio` is the largest decompressed-to-compressed ratio. It is not applied while the output is still under 4 KiB, so tiny bodies are not refused for compressing well.

A body that breaches either limit is answered with `413` and the connection is closed. A body that is corrupt or cut short is answered with `400`. Truncation is detected for both codings (gzip by its length trailer, brotli by the decoder state). Only single-member gzip is accepted. Every decompressed body is recorded in the `twp.body.decompressed_bytes` histogram, tagged `direction=request`; see [Metrics](https://github.com/justcoding121/titanium-web-proxy/wiki/Metrics).

Scope: gzip and brotli request bodies on the session path, after the headers are decoded, including HTTP/2 and HTTP/3. Extended CONNECT and the compressed fast path are left unchanged. `Expect: 100-continue`, `deflate`, and stacked encodings are forwarded as sent.

### Graceful reload

Change routes and backends without dropping connections:

```shell
titanium reload -c twp.yaml
```

| What | Live reload? |
|------|----------------|
| Routes, transforms, clusters / destinations, LB algorithm | Yes |
| `server:` timeouts, pooling, protocol flags, decrypt skip hosts | Yes |
| Listeners (bind / port / type) | No — restart |
| Certificate files on disk (paths under `certificates` / SNI items) | Yes — content watch hot-reloads PEM/PFX |
| ACME config keys / first issue | Background issue and renewal; no restart for file swap |
| Plus plugins (WAF, JWT, gRPC-JSON, discovery options) | No — restart |
| Static files, access log path | No — restart |

| How | Notes |
|-----|--------|
| `titanium reload -c <config>` | All OS (Windows named event; Unix SIGHUP) |
| Unix **SIGHUP** / systemd `systemctl reload` | Unit includes `ExecReload=/bin/kill -HUP $MAINPID` |
| `titanium run --watch` | Debounced file watch (optional) |
| Plus `PUT /v1/snapshot` | Programmatic route/cluster swap without editing the file |

With `--watch`, Titanium watches the directory that contains the config file, so Kubernetes ConfigMap and Secret updates work: kubelet publishes a new revision by atomically repointing the `..data` symlink, and `--watch` notices that swap. Files referenced through `*File` secret settings are watched the same way. Events are debounced (250 ms) and compared by content hash, so one swap causes exactly one reload; a 30 s content-hash poll covers mounts that do not deliver file events. The same applies to the certificate files used by `server.tls` and client-certificate authorities.

Invalid reloads keep the previous routes and clusters; the process stays up. Titanium keeps listeners bound and in-flight sessions on the old cluster snapshot until they finish.

### Code-only callbacks

These cannot be set from YAML; wire them in Library / C# code:

- `ProxyBasicAuthenticateFunc`, `ProxySchemeAuthenticateFunc` (and related realm/schemes on `ProxyServer`)
- `WinAuthCredentialsProvider`
- `GetCustomUpStreamProxyFunc`, `CustomUpStreamProxyFailureFunc`
- `ShouldInterceptHttp`
- `BufferPool`, `Logging.LoggerFactory`, custom `CertificateStorage`

## See also

- [Limits and escape hatches](/docs/limits)
- [Why did my request fail](/docs/troubleshooting)
- [CLI](/docs/cli)
