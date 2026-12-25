# HTTP/3 (QUIC) Support

> For CLI and Inspector operators, and for .NET library users.

CLI and Inspector enable HTTP/3 toward origin servers when QUIC is supported. The library property `EnableHttp3` stays off until the host turns it on. Explicit HTTP/3 on the proxy listener is a separate opt-in (`ExplicitProxyEndPoint.EnableHttp3`, default `false`). HTTP/3 is built on `System.Net.Quic` and the MsQuic native library, or on the managed QUIC stack when `UseManagedQuicStack` is on.

> Library code that sets `EnableHttp3`, `TransparentQuicProxyEndPoint`,
> `TransparentProxyEndPoint.EnableHttp3`, `ExplicitProxyEndPoint.EnableHttp3`,
> `ExplicitQuicProxyEndPoint`, or `BeforeQuicAuthenticateEventArgs` suppresses `TWP001`:
> ```csharp
> #pragma warning disable TWP001
> proxyServer.EnableHttp3 = true;
> #pragma warning restore TWP001
> ```

## Prerequisites

### CLI / Inspector products

Release zips **bundle MsQuic natives** for:

| RID | Typical host |
| --- | --- |
| `win-x64` | Windows 11 / Server 2022+ (OS MsQuic; no DLL in zip) |
| `linux-x64` / `linux-arm64` | Linux (64-bit) / Linux (ARM), glibc |
| `linux-musl-x64` / `linux-musl-arm64` | Alpine (64-bit) / Alpine (ARM) |
| `osx-x64` / `osx-arm64` | macOS (Intel) / macOS (Apple silicon) |

Linux/macOS natives sit next to the binary with `$ORIGIN` / `@loader_path` RPATH so `QuicListener.IsSupported` works without a system package. See [CLI/Inspector packaging](#user-content-cliinspector-packaging).

```bash
titanium http3-deps status
titanium http3-deps install   # apt / dnf / zypper / apk / brew — edge hosts only
```

### NuGet library hosts

Embedding `Titanium.Web.Proxy` does **not** ship MsQuic:

- **Windows**: Windows 11 / Server 2022 or later (in-box MsQuic).
- **Linux**: install `libmsquic` from [packages.microsoft.com](https://packages.microsoft.com) (or `apk add libmsquic` on Alpine). Example on Ubuntu:

```bash
curl -fsSL --proto '=https' --tlsv1.2 \
  "https://packages.microsoft.com/config/ubuntu/$(. /etc/os-release; echo $VERSION_ID)/packages-microsoft-prod.deb" \
  -o packages-microsoft-prod.deb
sudo dpkg -i packages-microsoft-prod.deb && rm packages-microsoft-prod.deb
sudo apt-get update && sudo apt-get install -y libmsquic
```

- **macOS**: bundle `libmsquic`, `libssl`, and `libcrypto` with `@loader_path`, or `brew install libmsquic`.

At runtime: `System.Net.Quic.QuicListener.IsSupported == true`, or `UseManagedQuicStack` — check this before enabling HTTP/3.
Inbound HTTP/3 is one of:

- `TransparentQuicProxyEndPoint` (UDP-only transparent/NAT)
- `TransparentProxyEndPoint` with `EnableHttp3 = true` (TCP+UDP reverse listen)
- `ExplicitProxyEndPoint.EnableHttp3` (TCP+UDP explicit proxy; default `false`)
- `ExplicitQuicProxyEndPoint` (UDP-only explicit proxy)

The [RPS saturation](https://github.com/justcoding121/titanium-web-proxy/actions/workflows/rps-saturation.yml) workflow installs `libmsquic` on `ubuntu-latest` and asserts in-box MsQuic on `windows-latest` so HTTP/3 probe arms run on both OS.

## CLI/Inspector packaging

Publish wiring lives in `tools/packaging/` (`http3-native.lock.json`, `bundle-http3-native.ps1`, `THIRD-PARTY-HTTP3.txt`) and `.github/workflows/release.yml`.

| RID family | What is in the zip | Host packages (not in zip) |
| --- | --- | --- |
| Windows | No `msquic.dll` — OS component | — |
| glibc Linux | `libmsquic.so*` with `patchelf` RPATH `$ORIGIN`. OpenSSL is not bundled | `libnuma1` and `libssl3` via apt |
| musl Linux (Alpine) | `libmsquic.so*` from the Alpine `.apk`. OpenSSL is not bundled (never mix a glibc `.so` into this zip) | `numactl`, `lttng-ust`, `libssl3`, `libcrypto3`, and `icu-libs` via apk. Without `icu-libs` the self-contained binary stops before it listens |
| macOS | `libmsquic.dylib`, `libssl.3.dylib`, `libcrypto.3.dylib` with `@loader_path` via `install_name_tool` | — |

LGPL/GPL natives (`libnuma`, `lttng-ust`, `liblttng-ust-ctl`, `libmsquic.lttng`) are **not** redistributed.

## Alpine / Kubernetes

Prefer Alpine (or other musl) images with the **`linux-musl-x64`** or **`linux-musl-arm64`** CLI zip. Do not extract a `linux-x64` glibc zip into an Alpine container — MsQuic will fail to `dlopen`.

## `http3-deps` fallback

When `QuicListener.IsSupported` is false (wrong RID, stripped natives, old glibc):

```bash
titanium http3-deps status
titanium http3-deps install
```

Detects apt (Microsoft repo), dnf/zypper, `apk add libmsquic`, or `brew install libmsquic`. Opt-in; needs network and sudo/admin. Not automatic in MSI / AppImage / zip installs.

## Quick start — reverse dual-listen (HttpClient / browsers)

Same IP:port speaks TLS H1/H2 over TCP and H3 over UDP, and injects `Alt-Svc: h3=":PORT"` on H1/H2
responses so `HttpClient` (`HttpVersion.Version30` + `RequestVersionExact`) and Alt-Svc discovery work:

```csharp
#pragma warning disable TWP001
var proxy = new ProxyServer { EnableHttp3 = true, EnableHttp2 = true };

if (QuicListener.IsSupported)
{
    var reverse = new TransparentProxyEndPoint(IPAddress.Any, 443, decryptSsl: true)
    {
        EnableHttp3 = true,
        ForwardHost = "127.0.0.1",
        ForwardPort = 8080,
        ForwardCleartext = true,
        GenericCertificateName = "localhost",
        MaxInboundBidirectionalStreams = 256,
    };
    reverse.BeforeQuicAuthenticate += (_, e) =>
    {
        e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        return Task.CompletedTask;
    };
    reverse.BeforeSslAuthenticate += (_, e) =>
    {
        e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        e.AllowHttpProtocolTranslation = true;
        return Task.CompletedTask;
    };
    proxy.AddEndPoint(reverse);
}
#pragma warning restore TWP001

proxy.Start();
```

## Quick start — transparent UDP-only

```csharp
#pragma warning disable TWP001 // Experimental HTTP/3 API
var proxy = new ProxyServer();

// Guard with IsSupported so the app degrades gracefully on unsupported platforms.
if (QuicListener.IsSupported)
{
    // Opt in to HTTP/3.
    proxy.EnableHttp3 = true;

    // Add a transparent QUIC endpoint on UDP 443.
    var quicEndPoint = new TransparentQuicProxyEndPoint(IPAddress.Any, 443)
    {
        // Optional: plug in your own NAT-original-destination resolver.
        // OriginalDestinationResolver = new MyNatResolver(),

        // Optional: tune QUIC connection limits.
        MaxInboundBidirectionalStreams = 100,
        IdleTimeout = TimeSpan.FromSeconds(30),
    };
    proxy.AddEndPoint(quicEndPoint);

    // Hook into QUIC connections (analogous to BeforeSslAuthenticate for TCP).
    quicEndPoint.BeforeQuicAuthenticate += (sender, e) =>
    {
        // Optionally pin the origin protocol for all streams on this connection.
        // e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;

        // Optionally override certificate validation.
        // e.CertificateValidationCallback = MyValidator;
        return Task.CompletedTask;
    };
}
#pragma warning restore TWP001

// All existing event hooks work unchanged.
proxy.BeforeRequest += async (sender, e) =>
{
    // e.HttpClient.Request.Url — the full request URL.
    // e.UpstreamHttpProtocol — override origin protocol for this stream only.
};

proxy.Start();
```

## Protocol auto-selection (default behaviour)

When `UpstreamHttpProtocol.Auto` (the default) is in effect, the proxy selects the outbound protocol
as follows (evaluated at CONNECT / new TCP request setup — not by flipping streams on an already-open
H2↔H2 MITM session):

1. **HTTP/3** — if `EnableHttp3 == true` and the origin is already in `Http3OriginCapabilityCache`
   (from a prior `Alt-Svc` response and/or a completed background HTTPS/SVCB lookup). Background QUIC
   warm-up starts when the cache is filled so the handshake is often already done; a cache hit on a
   **new** CONNECT or HTTP/1.1 request still selects HTTP/3 even if that origin is not yet warm.
   SVCB discovery never blocks the first connection.
2. **HTTP/2** — if the origin has been probed and supports HTTP/2 (via ALPN).
3. **HTTP/1.1** — fallback.

To force a specific protocol for a single request, set `SessionEventArgs.UpstreamHttpProtocol` inside
`BeforeRequest`.  To force it for every request on a QUIC connection, set it on the `BeforeQuicAuthenticateEventArgs`.

## When an HTTP/3 origin is slow or unreachable

How the proxy reacts depends on whether HTTP/3 was **chosen** (Auto) or **forced**
(`UpstreamHttpProtocol.Http3`).

**Auto — the proxy may fall back to TCP:**

- **Cold handshake race.** With no live QUIC connection to the origin and an HTTP/2 TCP leg, QUIC gets a
  250 ms head start. If the handshake has not finished by then, the proxy opens the TCP/HTTP/2 connection in
  parallel and uses whichever is ready first. Concurrent requests for the same cold origin share that
  outcome instead of each paying its own failed handshake.
- **Silent origin.** After a safe request with no body (`GET`, `HEAD`, `OPTIONS`) is written, the first
  response frame has a 5 s deadline. If QUIC stays completely silent, the stream is abandoned, the connection
  is retired, and the same request is replayed once over TCP. The wait continues instead when the connection
  has delivered a response on another stream in that window (the path is alive, only this origin is slow) and
  for `Accept: text/event-stream` requests (they legitimately stay quiet). Requests that carry a body or use
  another method are never replayed, because the origin may already have processed them.
- **Broken-origin backoff.** An origin that fails this way, or whose QUIC connection idles out after a request
  was sent, is marked broken and stays on TCP for 5 minutes. Each further failure after the window ends
  doubles it, up to 1 hour. Only a completed QUIC exchange clears the mark.

**Forced HTTP/3 — fails closed.** There is no TCP race, no stall replay, and no TCP fallback, in both the
session path and the lightweight forced-H3 fast path used by reverse routes. A dead QUIC origin returns an
error to the client rather than silently changing transport.

When `ProxyBasicAuthenticateFunc` or `ProxySchemeAuthenticateFunc` is set, HTTP/3 answers 407 with
`proxy-authenticate` and no `proxy-connection` header. Those listeners skip the session-less fast path,
because the 407 needs a session. Listeners that leave authentication unset keep the fast path.

An HTTP/3 to HTTP/3 forward can replay a gateway status (502, 503, 504, or the cluster list) onto the
next destination when the body was not half-sent. Extended CONNECT is never replayed. The session-less
fast path has no session, so it does not take this retry.

## Alt-Svc automatic discovery

When a response is received from an origin that advertises HTTP/3 via the `Alt-Svc` header, the proxy
automatically caches the capability:

```
Alt-Svc: h3=":443"; ma=86400
```

**New** Auto-mode connections to the same host:port then use HTTP/3 transparently (when
`EnableHttp3 == true`) — for example a later CONNECT that selects the cold H2→H3 bridge, or an
HTTP/1.1 request that routes through `Http3OriginBridge`. Background QUIC warm-up starts when the
cache is filled so that handshake is often already done. An already-open H2↔H2 MITM session does
**not** upgrade individual multiplexed streams to H3 mid-connection (that mix has been observed to
trigger client `ERR_HTTP2_PROTOCOL_ERROR`); those streams stay on the attached H2 origin until the
tunnel ends. The cache entry expires after the advertised `ma` (max-age) duration and is trimmed
periodically. There is no public eviction API; to force a protocol for a given request or
connection, set `SessionEventArgs.UpstreamHttpProtocol` or `BeforeQuicAuthenticateEventArgs.UpstreamHttpProtocol`.

When a QUIC connect fails before any request bytes are sent (a UDP blackhole, a handshake timeout), Auto mode
stays on TCP for that origin and advertisements cannot bring HTTP/3 back during that window. The first window is
5 minutes. Each failure after a window ends doubles the next one, up to 1 hour, and a failure that arrives while a
window is open only restarts it. A completed QUIC exchange clears the streak; a quiet hour after the last window
forgets it.

## Browsers behind an explicit proxy

OS system-proxy settings still name a TCP host:port, and browsers that follow them still open the proxy over TCP. An explicit HTTP proxy then carries that traffic as TCP (`CONNECT`). QUIC to the origin cannot go through that TCP tunnel, but the origin's `Alt-Svc: h3` header is forwarded unchanged. A browser that then opened UDP directly to the origin would skip the proxy, so those requests would never appear in Inspector. A client that speaks HTTP/3 to the proxy itself is a different path: see [Explicit HTTP/3 proxy](#user-content-explicit-http3-proxy).

Checked locally with Chrome, Edge, and Firefox, QUIC left enabled and loopback not on the bypass list: each browser kept its later requests on the proxy, and a UDP socket on the advertised HTTP/3 port received nothing. Safari was not in that run; check it by hand if you need it. The proxy's own HTTP/3 warmup sends UDP as well, so that check turns origin HTTP/3 off on the proxy and only counts browser datagrams.

## HTTPS/SVCB DNS discovery (opt-in)

In addition to reactive `Alt-Svc` caching, you can enable **proactive** HTTP/3 capability discovery via
RFC 9460 HTTPS resource record queries:

```csharp
#pragma warning disable TWP001
proxyServer.EnableHttp3 = true;
// EnableHttpsSvcbDnsDiscovery inherits EnableHttp3; set false to rely on Alt-Svc only.
proxyServer.EnableHttpsSvcbDnsDiscovery = true;

// Optional: override the OS-configured plain-UDP DNS server (best-effort default).
// proxyServer.DnsServerEndPoint = new IPEndPoint(IPAddress.Parse("192.168.1.1"), 53);
#pragma warning restore TWP001
```

When enabled, Auto-mode CONNECT/request paths never await DNS. A cache miss queues a single coalesced
background HTTPS RR lookup; if it finds ALPN `h3`, later connections to that origin use HTTP/3.
First-connection adoption also still comes from `Alt-Svc` on the first response.

**Behavior:**

- Queries are sent over UDP to `DnsServerEndPoint` with a 500 ms timeout.
- Positive results are cached with the record's TTL, capped at 1 hour.
- NXDOMAIN and NOERROR-without-`h3` are definitive negatives (1-minute TTL).
- SERVFAIL/REFUSED/timeouts/truncation use short transient suppression plus resolver backoff.
- Query coalescing: concurrent misses for the same origin share one in-flight DNS query.
- The resolver is pluggable: set `ProxyServer.HttpsSvcbResolver` to a custom `IHttpsSvcbResolver`
  implementation (e.g. for testing with pre-built responses).

> **Note:** Background SVCB discovery no longer adds DNS latency to page loads. Enable it when you
> want earlier H3 adoption than `Alt-Svc` alone. `DnsServerEndPoint` already defaults to the first
> usable OS-configured plain-UDP DNS server; set it explicitly only when you need a different resolver.
> Disable discovery if your DNS path cannot answer HTTPS RRs usefully.

## Protocol bridges

HTTP/3 participates in four of the seven translation pairs (plus native H3↔H3). The full client→origin
matrix, including TCP HTTP/1.1 ↔ HTTP/2 translation, is on
[Protocol Support — Protocol bridges](Protocol-Support#user-content-protocol-bridges).

HTTP/3-specific limits:

- **H2 → H3** is cold CONNECT only (`SendHttp2ToHttp3Bridge`). Mid-connection Alt-Svc upgrades on an
  existing H2↔H2 MITM relay are not taken.
- A configured upstream proxy cannot speak QUIC CONNECT or SOCKS UDP ASSOCIATE; those requests fall
  back to `ForwardOverTcpAsync`.
- Inbound HTTP/3: **UDP-only transparent** (`TransparentQuicProxyEndPoint`), **dual-listen reverse**
  (`TransparentProxyEndPoint.EnableHttp3`), **dual-listen explicit** (`ExplicitProxyEndPoint.EnableHttp3`,
  default off), or **UDP-only explicit** (`ExplicitQuicProxyEndPoint`). See
  [Explicit HTTP/3 proxy](#user-content-explicit-http3-proxy).

## Per-request overrides

The following `SessionEventArgs` properties override the global defaults for a single request stream:

| Property | Overrides | Notes |
|----------|-----------|-------|
| `UpstreamHttpProtocol` | `BeforeQuicAuthenticateEventArgs.UpstreamHttpProtocol` | Set in `BeforeRequest`; changing it afterward has no effect. |
| `ConnectTimeout` | `ProxyServer.ConnectTimeOutSeconds` | Controls the QUIC handshake timeout for new origin connections; on TCP it also bounds each origin TLS handshake and upstream proxy `CONNECT` answer after the socket connects. |
| `MaxBufferedBodyBytes` | `ProxyServer.MaxBufferedBodyBytes` | Limits response body buffering for this stream. |
| `NetworkFailureRetryAttempts` | `ProxyServer.NetworkFailureRetryAttempts` | Set to `0` for non-idempotent methods. |
| `OriginHttpVersionPolicy` | `ProxyServer.OriginHttpVersionPolicy` | Controls request-line HTTP version for TCP-based origin connections. |

## QPACK

Titanium Web Proxy implements two QPACK modes:

### Static-table mode (default)

By default, the encoder sends Required Insert Count = 0 on every field section and never synchronises the
dynamic table. This is fully interoperable with all RFC 9204-compliant peers and involves no per-connection
state, but sacrifices some header-compression efficiency on repeated headers.

### Dynamic-table mode (opt-in)

Set `ProxyServer.EnableQpackDynamicTable = true` to enable full RFC 9204 dynamic table support:

```csharp
#pragma warning disable TWP001
proxyServer.EnableHttp3 = true;
proxyServer.EnableQpackDynamicTable = true; // opt-in
#pragma warning restore TWP001
```

When enabled, per accepted QUIC connection:

- The proxy opens the QPACK encoder and decoder unidirectional control streams.
- It advertises `SETTINGS_QPACK_MAX_TABLE_CAPACITY = 4096` and `SETTINGS_QPACK_BLOCKED_STREAMS = 0`
  to the client - the proxy never blocks a stream waiting for dynamic-table insertions.
  Inbound Required Insert Count decoding and encoder-stream Set Capacity instructions are capped at
  that advertised 4096 (advertise-what-you-enforce); a larger Set Capacity is
  `QPACK_ENCODER_STREAM_ERROR`.
- A `QpackDynamicTable` (thread-safe via `ReaderWriterLockSlim`) tracks inbound and outbound table entries
  as absolute indices, per RFC 9204 §3.
- Because `SETTINGS_QPACK_BLOCKED_STREAMS = 0` is advertised, decoding an incoming HEADERS block whose
  Required Insert Count has not yet been satisfied is a protocol violation by the peer rather than
  something the proxy waits out: the decoder immediately raises `QPACK_DECOMPRESSION_FAILED` and the
  connection is aborted, per RFC 9204 §2.1.2/§4.5.1.1. It never suspends decoding to wait for
  acknowledgment.
- Section Acknowledgments are queued on a bounded `Channel` (capacity 1000, `DropNewest` on overflow) and
  written to the client's decoder stream by a background `QpackDecoderStreamWriter` task.
- In-flight eviction protection: a table entry cannot be evicted while any open request stream holds a
  reference to it (tracked per stream by absolute index). This satisfies RFC 9204 §2.1.1.

> **Note:** Dynamic table support adds per-connection state (inbound + outbound tables, two extra QUIC
> streams, and a background drain task). Leave `EnableQpackDynamicTable = false` if your traffic has a
> high connection churn rate or if header repetition is low.

### QPACK configuration

| Property | Default | Description |
|----------|---------|-------------|
| `EnableQpackDynamicTable` | `false` | Enables RFC 9204 dynamic table synchronisation for HTTP/3 connections. |

## Transparent QUIC endpoint configuration

`TransparentQuicProxyEndPoint` exposes additional settings beyond the base `ProxyEndPoint`:

| Property | Default | Description |
|----------|---------|-------------|
| `OriginalDestinationResolver` | `null` (uses `RemoteEndPoint`) | Plug-in for resolving pre-NAT destination. |
| `MaxInboundBidirectionalStreams` | `100` | Maximum concurrent HTTP/3 request streams per connection. |
| `MaxInboundUnidirectionalStreams` | `3` | Minimum 3 (control + QPACK encoder/decoder); values below 3 are clamped to 3. |
| `HandshakeTimeout` | `30 s` | QUIC TLS handshake deadline. |
| `IdleTimeout` | `60 s` | Connection idle timeout. |
| `AdvertiseToHttpClients` | `false` | Documented for origin-upgrade scenarios; unused on UDP-only endpoints (no H1/H2 listen). Prefer dual-listen reverse below for client-facing Alt-Svc. |

## Dual-listen reverse HTTP/3 (`TransparentProxyEndPoint.EnableHttp3`)

When `EnableHttp3` is set on a TLS-terminating `TransparentProxyEndPoint` (and `ProxyServer.EnableHttp3`
is true), `Start()` binds TCP first, then a QUIC listener on the **same** port. H1/H2 responses from
that endpoint receive `Alt-Svc: h3=":PORT"; ma=86400` when the origin did not already send Alt-Svc.

| Property | Default | Description |
|----------|---------|-------------|
| `EnableHttp3` | `false` | Dual-listen reverse HTTP/3. Requires `DecryptSsl = true`. The CLI turns this on for a decrypting listener when QUIC is supported. |
| `BeforeQuicAuthenticate` | — | Per-connection QUIC policy (same as transparent QUIC). |
| `MaxInboundBidirectionalStreams` | `100` | Per QUIC connection stream limit. |
| `HandshakeTimeout` / `IdleTimeout` | `30 s` / `60 s` | Same semantics as `TransparentQuicProxyEndPoint`. |

The QUIC certificate on a transparent or reverse listener is a leaf for the client SNI, or `GenericCertificateName` when the ClientHello has no SNI. When `ForwardHost` is set, that host (and `ForwardPort`) is the origin the proxy dials. The certificate name and the forward target are chosen separately.

## Explicit HTTP/3 proxy

A client that already knows the proxy address can speak HTTP/3 to it. Two listener shapes:

| Listener | Transport | Default |
| --- | --- | --- |
| `ExplicitProxyEndPoint.EnableHttp3` | TCP and UDP on the same IP:port | `false`. Also needs `ProxyServer.EnableHttp3`. |
| `ExplicitQuicProxyEndPoint` | UDP only | `EnableHttp3` is on. That port has no TCP listener. |

The outer handshake presents the proxy identity certificate: `GenericCertificate` when it is set, otherwise a leaf for `GenericCertificateName` (default `localhost`). Inner tunnels still follow `DecryptSsl`.

Classic `CONNECT` (no `:protocol`) and `:protocol = connect-tcp`, when that token is advertised, carry the tunnel in HTTP/3 DATA frames. `DecryptSsl = true` terminates the inner TLS and runs the existing HTTP pipeline (MITM). `DecryptSsl = false`, a host excluded from decryption, or `BeforeTunnelConnectRequest` clearing `DecryptSsl`, relays opaque TCP and does not mint an origin certificate. The same event can deny the tunnel.

`connect-tcp` is advertised when `AcceptConnectTcp` is set on the listener, or when `ProxyServer.EnableConnectTcp` is true for an explicit listener. Reverse listeners do not inherit that process flag.

```csharp
#pragma warning disable TWP001
proxy.EnableHttp3 = true;
var explicitEp = new ExplicitProxyEndPoint(IPAddress.Loopback, 8000, decryptSsl: true)
{
    EnableHttp3 = true,
    GenericCertificateName = "localhost",
};
proxy.AddEndPoint(explicitEp);
proxy.AddEndPoint(new ExplicitQuicProxyEndPoint(IPAddress.Loopback, 8443, decryptSsl: true));
#pragma warning restore TWP001
```

When `ProxyBasicAuthenticateFunc` or `ProxySchemeAuthenticateFunc` is set, explicit HTTP/3 `CONNECT` and ordinary HTTP/3 requests answer 407 with `proxy-authenticate` and no `proxy-connection` header. Those listeners skip the session-less fast path, because the 407 needs a session.

### Alt-Svc on an explicit TCP listener

Explicit TCP listeners do not inject `Alt-Svc` unless `AltSvc.Enabled` is true. `ProxyServer.Start` then requires a backing UDP listener:

- same-port `EnableHttp3 = true`, or
- `AltSvc.Port` (optional `AltSvc.Host`), or
- `Http3AltSvcEndPoint` set to an `ExplicitQuicProxyEndPoint` registered on the same server.

An enabled advertisement with none of those throws. Assign a new `AltSvcOptions` to change the header; editing fields on the current instance is ignored because the header text is cached on assignment. `AltSvc.Host` produces `h3="host:port"`. Omitting it keeps `h3=":port"`, unless the linked UDP endpoint is bound to a different address.

OS system-proxy APIs (WinHTTP, the macOS system proxy, and `$http_proxy` / `$https_proxy`) are still a TCP host and port. Browsers that follow those settings still open the proxy over TCP. A client uses explicit HTTP/3 when it is pointed at the UDP listener, or when it honors an `Alt-Svc` value this proxy actually sends.

Inspector keeps **Accept HTTP/3 from browsers** off in Network Settings. That switch is separate from **HTTP/3 to servers**. **Advertise HTTP/3 to browsers** sends same-port `Alt-Svc` only while the accept switch is on.

### CLI listeners

```yaml twp
listeners:
  - type: explicit
    port: 8000
    decryptSsl: true
    enableHttp3: true
    genericCertificateName: localhost
    altSvc:
      enabled: true
      host: proxy.example
      port: 8000
  - type: explicit-quic
    port: 8443
    decryptSsl: true
  - type: transparent
    port: 443
    decryptSsl: true
    forwardHost: 127.0.0.1
    forwardPort: 8080
    enableHttp3: true
    altSvc:
      enabled: true
  - type: quic
    port: 443
```

`type: explicit` leaves HTTP/3 off when `enableHttp3` is omitted. `altSvc` on that listener needs `enableHttp3: true` or `altSvc.port` (startup rejects an advertisement with neither). `type: explicit-quic` is UDP-only.

`type: transparent` is the dual-listen reverse proxy. When `decryptSsl` is true and HTTP/3 is available, omitting `enableHttp3` turns dual-listen on. The QUIC certificate follows the client SNI. The origin is `forwardHost` / `forwardPort` when those are set. `type: quic` and `type: transparent-quic` are the UDP-only transparent listener.

### CONNECT-UDP on HTTP/3

See [MASQUE](MASQUE). On an HTTP/3 listener with `acceptConnectUdp`, when both peers negotiate RFC 9221 `max_datagram_frame_size` and RFC 9297 `SETTINGS_H3_DATAGRAM` (`0x33`), UDP rides QUIC DATAGRAM frames: a variable-length quarter stream ID, context ID 0, then the UDP payload. Otherwise the tunnel uses RFC 9297 capsules on the request stream.

### Transparent UDP inject

`HandleTransparentQuicDatagramAsync` feeds a redirected datagram to an injected listener (`ManagedQuicListener.CreateInjected`). The accept loop is the full `Http3Connection` loop for that original destination. It requires `UseManagedQuicStack`. The listener does not open its own socket; replies go back through the caller's send callback.

## Limitations

- **Explicit HTTP/3 is opt-in, and system proxy stays TCP**: see
  [Explicit HTTP/3 proxy](#user-content-explicit-http3-proxy). OS proxy APIs do not name a UDP proxy, so a browser on the system proxy still uses TCP until something points it at the HTTP/3 listener.
- **QPACK dynamic table is opt-in**: static-table-only mode is the default; see [QPACK](#user-content-qpack) above.
- **Upstream proxy with QUIC falls back to TCP**: `System.Net.Quic` does not support HTTP CONNECT
  tunnelling or SOCKS5 UDP ASSOCIATE. When a per-request or global upstream proxy is configured, the
  QUIC leg gracefully falls back to `ForwardOverTcpAsync` where the proxy rules are honoured on the
  TCP connection.
- **No 0-RTT**: early data is not supported by `System.Net.Quic` in .NET 10.
- **No connection migration**: `System.Net.Quic` does not expose migration APIs.
- **No server push**: removed from RFC 9114.
- **macOS**: see [macOS](#user-content-macos) below.

### System proxy and CONNECT-UDP

OS proxy configuration is still TCP-only, as described under [Explicit HTTP/3 proxy](#user-content-explicit-http3-proxy). Browsers that honor the system proxy keep the proxy leg on TCP. They do not use SOCKS5 UDP ASSOCIATE for QUIC.

CONNECT-UDP (RFC 9298) is a separate tunnel. With decryption and the managed QUIC stack it terminates inner QUIC; otherwise it relays opaque UDP. See [MASQUE](MASQUE).

## macOS

**CLI / Inspector:** Release `osx-x64` / `osx-arm64` zips already bundle `libmsquic`, `libssl`, and `libcrypto` with `@loader_path`. Prefer those zips over a manual Homebrew install.

**Local Debug / `dotnet run` (macOS):** Builds copy Homebrew natives beside the output, but framework-dependent hosts still need that folder on `DYLD_FALLBACK_LIBRARY_PATH` because `System.Net.Quic` loads MsQuic by leaf name only (not from `AppContext.BaseDirectory`). Inspector and CLI call `Http3NativeBootstrap.EnsureAppLocalMsQuicVisible` at startup (and regenerate `Properties/launchSettings.json` on build) so a normal Debug launch enables HTTP/3 after `brew install libmsquic openssl@3`.

**NuGet library hosts:** MsQuic is **not** bundled with the .NET runtime on macOS. Bundle `libmsquic`,
`libssl`, and `libcrypto` alongside your application and configure `@loader_path` so the libraries
can locate each other locally, then call `Http3NativeBootstrap.EnsureAppLocalMsQuicVisible` before the first `QuicListener.IsSupported` check (or ship self-contained so `System.Net.Quic.dll` sits next to the dylibs). Alternatively: `brew install libmsquic` or `titanium http3-deps install` on a machine that has the CLI.

See the [MsQuic GitHub](https://github.com/microsoft/msquic) for library build and bundling instructions.

## ECH (Encrypted Client Hello) constraints

HTTP/3 transparent interception is **incompatible with ECH** when ECH is enabled for a domain's DNS record.
ECH encrypts the TLS `ClientHello` (including the SNI) using a public key published in a HTTPS/SVCB DNS
record. Because TWP performs TLS termination it must read the SNI to select the correct MITM certificate —
ECH prevents this.

**Remediation options:**
- Configure managed DNS to omit HTTPS/SVCB `ech=` parameters for intercepted domains.
- Deploy a managed DNS resolver that strips or ignores ECH hints for intercepted networks.
- Managed clients (e.g., corporate devices) can disable ECH via group policy or browser flags.
- For development/testing proxies: most browsers only enable ECH when a valid DNS HTTPS record with `ech=`
  is present; a split-horizon DNS that returns a plain A/AAAA record disables it automatically.

## UDP/NAT/firewall setup

Unlike TCP transparent proxying (which uses standard `SO_ORIGINAL_DST`/`IP_TRANSPARENT`), HTTP/3 requires
**UDP interception**:

**Linux (iptables/nftables):**
```
# Redirect inbound UDP 443 to the proxy's QUIC listener (e.g. UDP 44300)
iptables -t nat -A PREROUTING -p udp --dport 443 -j REDIRECT --to-ports 44300
```
Implement `IOriginalDestinationResolver` using `getsockopt(SO_ORIGINAL_DST)` (for IPv4) or the
`IP6T_SO_ORIGINAL_DST` socket option (for IPv6) — the same technique used for TCP transparent proxying.

**Windows:** Windows does not expose `SO_ORIGINAL_DST` for UDP. Use WFP (Windows Filtering Platform) callout
drivers or a fixed-forward configuration (`ForwardHost`/`ForwardPort` on `TransparentQuicProxyEndPoint`)
instead of `IOriginalDestinationResolver`.

**macOS:** Use `pf` (Packet Filter) with a `rdr` rule to redirect UDP traffic, then read the original
destination via `getsockopt(SO_ORIGINAL_DST)`.

> **Note:** UDP 443 and TCP 443 can bind the same port number simultaneously — UDP and TCP are independent
> L4 protocols. A QUIC listener on UDP 443 and a TCP listener on TCP 443 do not conflict.

## Rollout / rollback runbook

**Current status:** HTTP/3 support is marked `[Experimental("TWP001")]`. Enable it with:
```csharp
#pragma warning disable TWP001
proxyServer.EnableHttp3 = true;
proxyServer.AddEndPoint(new TransparentQuicProxyEndPoint(...));
#pragma warning restore TWP001
```

**Rollback:** Set `EnableHttp3 = false` and remove UDP listeners (`TransparentQuicProxyEndPoint`, `ExplicitQuicProxyEndPoint`, or explicit `EnableHttp3`). For origins that
cached `h3` via Alt-Svc, they will fall back to TCP on the next request cycle. To accelerate rollback, send
`Alt-Svc: clear` in a response to the client for affected origins (strips all cached alternatives).

## See also

- [Protocol Support](Protocol-Support) — feature matrix for all protocols, including [protocol bridges](Protocol-Support#user-content-protocol-bridges).
- [MASQUE](MASQUE) — CONNECT-UDP, including HTTP/3 QUIC DATAGRAM frames.
- [Home](Home) — general usage and the rest of the public API surface.
- RFC 9114 — HTTP/3
- RFC 9204 — QPACK
- RFC 9000 — QUIC
- RFC 9221 — QUIC DATAGRAM frames
- RFC 9297 — HTTP datagrams
- RFC 9298 — CONNECT-UDP
- RFC 7838 — Alt-Svc
