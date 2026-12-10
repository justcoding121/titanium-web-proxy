> For operators and .NET library users deploying Titanium — what protections apply, and when they do not.

The 5.0 hardening pass (see [Migration from 4.x](Migration-from-4.x) for the full list of behavior
changes through current 7.x) closes a lot of gaps, but none of it should be read as a blanket
guarantee. This page calls
out where a protection is **conditional** — it only applies under a specific configuration or code
path — so you don't assume coverage you don't actually have.

## WebSocket frame validation only applies where the proxy decodes frames

The reserved-opcode rejection, pre-buffer frame-size validation, and RFC 6455-conformant close
handling described in [Protocol Support](Protocol-Support#user-content-websocket-safety) only run when the proxy
is actually parsing WebSocket frames — i.e. the connection was decrypted (`decryptSsl: true`, or plain
HTTP) and the WebSocket upgrade was intercepted by `WebSocketInterceptRelay`. Two paths bypass all of
this by construction, not by omission:

- **`decryptSsl: false`** on the endpoint/tunnel handling that connection: the TLS bytes are relayed
  opaquely end-to-end, so the proxy cannot see — let alone validate — anything inside them, WebSocket
  or otherwise.
- **Non-HTTP relay** on a `SocksProxyEndPoint`: traffic that doesn't look like HTTP at the start of the
  connection is relayed transparently to the SOCKS-negotiated destination with no HTTP or WebSocket
  parsing at all (see [SOCKS endpoint](Home#user-content-socks-endpoint)).

If you need the WebSocket protections, make sure the traffic in question is actually being decrypted
and intercepted, not relayed opaquely.

## Body-size budgets protect specific mechanisms, not "the body" in general

`MaxBufferedBodyBytes` (and its HTTP/2/HTTP/3 equivalents) now cumulatively bounds every
*whole-body-buffering* code path — see
[Cumulative body budgets](Migration-from-4.x#user-content-cumulative-body-budgets-are-now-enforced-end-to-end).
It does **not** bound:

- **The streaming hooks** (`OnRequestBodyWrite`/`OnResponseBodyWrite`, see
  [Streaming Bodies](Streaming-Bodies)) — by design, these process a body in bounded-size pieces with
  no cap on total length, so an endless stream (e.g. server-sent events) can run indefinitely. Memory
  stays flat *inside the proxy* regardless, but only because it never accumulates the body itself — if
  your own handler copies every piece it sees into a growing buffer, that accumulation is on you, not
  the proxy.
- **A custom `RespondStreaming` producer** you supply — the proxy imposes no ceiling on how much you
  choose to write.

Header blocks are bounded by their own limits, not by the body budgets. An HTTP/1 request or origin response
over `MaxHeaderCount` or `MaxHeaderAggregateBytes` (CLI keys `server.limits.maxHeaderCount` and
`server.limits.maxHeaderAggregateBytes`) is rejected under the `HeaderLimits` policy family: `431` for a request,
`502` for an origin response. HTTP/2 has its own decoded-header-list cap (`MaxDecodedHeaderListBytes`), and the
client header *read deadline* bounds time rather than bytes (see
[New: client header read deadline](Migration-from-4.x#user-content-new-client-header-read-deadline-opt-in)).
`LegacyCompatible` keeps `HeaderLimits` at `Observe`; see [Limits and escape hatches](Limits-and-Escape-Hatches).

Treat memory-exhaustion protection as scoped to the specific mechanism you're using, and prefer the
streaming APIs for anything whose size you can't bound in advance.

## HTTP/3 and QPACK hardening is inert until you opt in

Every HTTP/3-specific fix from this hardening pass — background-task ownership, the critical-stream
and missing-SETTINGS enforcement, the QPACK immediate-failure behavior instead of blocking, and the
HTTP/3 body budgets — only has any effect if `ProxyServer.EnableHttp3 = true`. The QPACK
dynamic-table-specific behavior further requires `ProxyServer.EnableQpackDynamicTable = true` on top of
that. Neither is on by default, and both remain marked `[Experimental("TWP001")]`: if you do opt in,
treat the HTTP/3 path as less battle-tested in production than the HTTP/1.x/HTTP/2 path, independent
of how thoroughly it's been hardened here.

## The root CA private key is protected from other users, not other processes as you

Moving the certificate store to a per-user folder and no longer passing the real PFX password on the
`certutil.exe` command line (see
[Certificate store relocated](Migration-from-4.x#user-content-certificate-store-relocated-to-a-per-user-protected-folder))
raises the bar from *"any local user or process on the machine can read the CA private key"* to *"any
process running as the same OS user account can."* That second bar is not, and cannot be, eliminated
by this proxy: a MITM TLS proxy must hold a CA private key somewhere accessible to itself at runtime in
order to sign leaf certificates, and any other code running as your account has the same filesystem
access you do. If your threat model includes other processes running as your own account (e.g. a
shared, multi-tenant build/CI user), protect the key with OS-level mechanisms outside the proxy's
control — a hardware-backed key store, a dedicated service account, or equivalent — rather than
expecting the file relocation alone to isolate it.

## Decrypt failure bypass is a heuristic, not fingerprint matching

`ProxyServer.EnableDecryptFailureBypass` (off by default in the library; on by default in Inspector) tunnels
later CONNECTs without decrypt after repeated **origin** TLS handshake failures under MITM, or after
MITM HTTPS **403/429 that carry a bot-management marker** (document navigations activate immediately and
meta-refresh onto a new opaque CONNECT; other requests use the shared strike threshold; synthetic
inspector/script responses are ignored). A marker is a vendor header (`cf-mitigated`, `x-datadome*`,
`x-amzn-waf-action`, `x-kpsdk-*`), `Server: AkamaiGHost`, a bot-management cookie (`_abck`, `bm_sz`,
`datadome`, `incap_ses_*`, `_px*`, ...), or "captcha" / "challenge" in a header name or value (CSP, CORS,
`WWW-Authenticate` and similar are skipped). A plain 403 or a `Retry-After` rate-limit 429 is never
learned. The check reads headers only; it does **not** fingerprint JA3 itself — TLS failures look like
ordinary `AuthenticationException`. False positives are possible; use a TTL/LRU-bounded session list and
**Promote** known-bad hosts into permanent tunnel-only exclusions. Post-MITM conversion of the forged-cert
session is impossible; seamless recovery relies on a new CONNECT. Learned hosts skip MITM prefetch.
Embedded proxies should leave the flag off unless they need this behavior.

## HTTP/2 relay-path header validation (`Http2RelayValidation`)

When interception is off and both legs are HTTP/2, Titanium relays compressed HPACK blocks
verbatim for throughput (`PolicyFamily.Http2RelayValidation = Disabled`, the `Balanced` default).
Semantic checks from RFC 9113 §8.3 (malformed pseudo-headers, connection-specific fields, and so on)
are skipped on that path by design.

- **`Observe`** — decode and log violations without rejecting; does not mutate headers.
- **`Enforce`** — decode and tear down with `GOAWAY(PROTOCOL_ERROR)` on violations.
  `ProxyProfile.PublicFacing` / `ProxyPolicyModes.AllEnforce` select this automatically.

Trust the upstream peer when leaving the default `Disabled`; switch to `Observe` then `Enforce`
when clients are untrusted.

## Inbound client certificates must carry the client-authentication EKU

On a transparent listener, `clientCertificateMode` of `allow` or `require` checks the client
certificate against the configured trust anchors. The certificate must include the
client-authentication extended key usage (`1.3.6.1.5.5.7.3.2`). A certificate with no EKU extension
is rejected. The check does not download certificates named in an authority-information-access URL.

## `IgnoreServerCertificateErrors` accepts all certificate errors

Setting `ProxyServer.IgnoreServerCertificateErrors = true` accepts **every** `SslPolicyErrors`
value — name mismatch, expired certificates, and untrusted CAs included. Prefer
`ServerCertificateValidationCallback` for scoped trust. A future major version will mark the
boolean property `[Obsolete]`.

## Async `ServerCertificateValidationCallback` and sync-context deadlocks

`SslStream.RemoteCertificateValidationCallback` is synchronous. If your async callback posts work
back onto the calling thread (typical on WPF/WinForms), a naive `.GetAwaiter().GetResult()` can
deadlock. Titanium keeps the `IsCompletedSuccessfully` fast path for already-completed callbacks
and otherwise runs the incomplete task via `Task.Run` so it does not capture the handshake
thread's `SynchronizationContext`.

## The Plus WAF screens requests by signature; it is not a full WAF

Titanium Plus can screen requests against a versioned built-in rule pack (`waf-pack-1`) and your own
YAML rules, score the matches, and refuse a request at a block threshold. It is signature-based
request screening with detect mode and anomaly scoring; it complements a managed WAF and does not
claim full OWASP Core Rule Set coverage.

- The default mode is `detect`: matches are logged and counted, nothing is refused. Move a route to
  `block` only after you have read the false positives.
- Only urlencoded forms, JSON, and the text fields of multipart bodies up to `waf.inspectBodyBytes`
  (default 8 KiB) are inspected. Chunked, compressed, over-limit, and binary bodies are not, and
  responses are never screened.
- Paranoia levels 2 and 3 match ordinary prose and markup. Use exclusions rather than disabling the
  WAF for a route.
- Turning screening on moves requests from H1 terminate-lite to the session path, which costs
  throughput. Re-measure on your hardware.
- Log lines carry rule ids and the path, not query strings or bodies.

Options, rule categories, and the per-route `waf` policy are in
[Plus](https://titaniumproxy.com/docs/plus#web-application-firewall-waf).

## The managed TLS and QUIC stacks default on

`UseManagedTlsStack` and `UseManagedQuicStack` default to true. Set either flag false before `Start`, or set `TITANIUM_MANAGED_STACK` to `0` or `false`, to keep `SslStream` and the platform QUIC types. While FIPS mode is on, `Start` falls back to those platform stacks unless `server.managedStackFipsOverride` or `TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1` is set. A config file that explicitly turns the stacks on under FIPS without that override is rejected at validation. The override keeps the managed stacks on the FIPS-approved algorithm set and leaves the stack unvalidated. Terminating QUIC that arrives as a raw datagram needs the QUIC flag, because the platform API does not hand those datagrams to a connection. The flags, the features that need them, and the FIPS override are on [Managed TLS and QUIC](Managed-TLS-and-QUIC).

## See also

- [Migration from 4.x](Migration-from-4.x) — cumulative behavior changes from 4.x through current 7.x.
- [Protocol Feature Support](Protocol-Support) — full Yes/No/Partial breakdown per protocol.
