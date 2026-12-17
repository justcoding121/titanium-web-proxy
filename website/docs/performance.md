# Performance

Titanium targets low-overhead reverse proxying and HTTPS interception: connection pooling, HTTP/2 multiplexing, and buffer reuse.

**RPS** is requests per second. gRPC bars are **RPC/s** (unary calls). Read **within** a chart (same OS), not Windows vs Linux as one number. Missing bars mean that peer cannot run that wire on that OS or that wire is currently unmeasured on that runner.

The managed stacks (`Titanium.Tls` and `Titanium.Quic`) are the product default and the numbers these charts plot, on Windows, Linux, and macOS. Future RPS runs use that default. A platform spotcheck (`SslStream` and MsQuic) is `--platform-stack` on the load probe, with the same pool caps, and is reported as a **Platform/Managed** ratio (platform sustain divided by managed sustain) in the wiki tables. The charts themselves stay on the managed TWP bars. HTTP/2 and HTTP/3 origin pools adapt from 1 connection under low concurrency up to 4. The load generator uses one handler per client connection. Interception mode uses a single origin HTTP/2 connection per authority.

## Benchmark reverse RPS (tiny requests)

Six reverse protocol shapes with **tiny keep-alive GET (~56 B)**, plus WebSocket and unary gRPC — one chart per OS, eight clusters, each bar a `core`-tier row and a median of three repeats. The six wire clusters are one commit; the WebSocket and gRPC clusters come from the last run that measured them, so read every bar inside its own cluster and prefer the peer-to-peer ratios over absolute RPS. How to read medals and workload shape: [Performance wiki](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-why-this-comparison-is-fair).

### Windows

![Benchmark reverse RPS on Windows](../../wiki/images/rps-benchmark-windows.png)

### Linux

![Benchmark reverse RPS on Linux](../../wiki/images/rps-benchmark-linux.png)

### macOS

macOS runs with the **managed client TLS stack** (`--client-tls managed`), so the TCP TLS wires measure normally. The platform `Network.framework` backend cannot sustain the TCP TLS 1.3 handshakes ([dotnet/runtime#138774](https://github.com/dotnet/runtime/issues/138774)), which is why the suite selects the managed stack on that runner. When hosted GitHub Actions `macos-*` runners are unavailable, a row may be measured on a local Apple Silicon macOS runner and is marked with **°** in the wiki tables; the footnote names neutral CPU/OS specs only.

![Benchmark reverse RPS on macOS](../../wiki/images/rps-benchmark-macos.png)

## Practical reverse RPS (64 KB / 256 KB)

The body sizes a reverse proxy actually carries: 64 KB and 256 KB GET plus 64 KB POST across the H1, H2 and H3 wires — seven clusters, same `core` evidence as the benchmark chart above.

### Windows

![Practical reverse RPS on Windows](../../wiki/images/rps-practical-windows.png)

### Linux

![Practical reverse RPS on Linux](../../wiki/images/rps-practical-linux.png)

### macOS

![Practical reverse RPS on macOS](../../wiki/images/rps-practical-macos.png)

RPS is requests per second (gRPC bars are RPC/s), on the same harness as peer proxies. Named comparison: [Performance](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance).

## Heavier reverse workloads

Larger bodies, POST, lossy links, TLS termination cost, and architecture-sensitive shapes (slow consumers, duplex, WebSocket H1 Upgrade). Full tables are on the [Performance wiki](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-heavier-reverse-workloads).

Additional real-world tables (wiki only, not plotted here): [bulk transfer](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-bulk-transfer), [server-sent events](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-server-sent-events), [large headers](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-large-headers), [tunnels](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-tunnels), [connection scale](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-connection-scale), [Unary gRPC H2→h2c](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-unary-grpc-h2-tls--h2c), [WebSocket H1 TLS→H1 TLS](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-websocket-h1-tls--h1-tls), [WebSocket RFC 8441](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance#user-content-websocket-h2-tls-8441--h1).

## Full measurements

Product 5×5 reverse/MITM matrices, saturation calibration, heavier reverse (bodies/POST/lossy/TLS/arch), unary gRPC (H2↔H2 and H2→h2c), and WebSocket (H1 Upgrade, dual-TLS H1, RFC 8441 H2) tables live on the [Performance wiki](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance). Profiling notes: [Performance profiling](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance-Profiling).

## Relay validation and throughput

The default `ProxyProfile.Balanced` keeps `PolicyFamily.Http2RelayValidation = Disabled`, so
H2↔H2 compressed relay forwards HPACK blocks without a semantic decode pass. Switching to
`PublicFacing` (or setting `Enforce` yourself) adds a full HPACK decode on that path — re-measure
with your RPS load probe after enabling if relay throughput matters for your workload.

---

*How we measure:* GitHub Actions runners — Windows / Linux at ~4 vCPU / 16 GiB, macOS (Apple silicon) at `macos-15` (3-core / 7 GB). Products are compared within an OS, not across OSes. Titanium versus peer proxies on the same client, origin, warmup, duration, and concurrency (sustain at 64). Absolute RPS varies slightly with runner noise. Named tables: [Performance wiki](https://github.com/justcoding121/titanium-web-proxy/wiki/Performance).
