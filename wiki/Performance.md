Throughput and footprint of **Titanium** as a reverse / edge proxy and as a decrypting (**MITM**) proxy, measured on the same harness against **YARP**, **nginx**, **HAProxy**, and **Envoy** where each OS can run them.

**RPS** is requests per second (gRPC tables use **RPC/s**). Numbers are Release builds on matched GitHub-hosted runners: Windows and Linux at **4 vCPU / 16 GiB**, macOS at **`macos-15` Apple Silicon 3-core / 7 GB**. We compare products within an OS, not OS against OS, so read within one table — absolute RPS is not comparable across operating systems. *Not possible* means that product cannot run that path on that OS; *Not measured* means the path exists but no published number yet.

For pooling knobs and certificate first-visit tuning, see [Performance and pooling](Home#user-content-performance-and-pooling). Only GitHub Actions medians are published here; cool-paired local runs are for pre-CI validation and are not comparable to these tables.

## Why this comparison is fair

- Same load generator, same origin process, and the same warmup / measure windows (2s / 8s).
- **Two tiers, both published as measured.** The suite splits each mode into a headline `core` tier (concurrency 16 and 64, median of **3** repeats) and an `exotic` long tail (one repeat at c = 64). `exotic` rows are marked **†** and carry less statistical weight than the `core` rows; they are still real measurements and are not hidden. The saturation mode keeps the full 8, 16, 32, 64 ladder.
- Every reverse arm is three OS processes: load generator + origin + proxy. Origin-direct omits the proxy; peers are never in-process with the client.
- Same runner class per table (`windows-latest` / `ubuntu-26.04` / `macos-15`). Laptop numbers are never mixed into these tables.
- Peers use equivalent TLS/ALPN and streaming-friendly settings on the same loopback shape. HAProxy and Envoy are Linux/macOS only — *Not possible* on Windows, so their columns are omitted there.
- MITM (HTTPS decryption with forged certificates) is Titanium-only; peers cannot MITM. The published MITM table is Linux only. It shows Titanium MITM overhead versus its own reverse path on the same wires.
- **Tiny keep-alive GET** (~56-byte JSON) is the industry RPS shape (same class as wrk / TechEmpower). It is also real for small JSON APIs and health checks.
- **HTTP/2 and HTTP/3** spread that concurrency across `min(concurrency, max(4 × cores, 16))` client connections, the same connection count h2load and wrk fix with `-c`. On these 4 vCPU runners that is 8, 16, 16, and 16 connections at c = 8, 16, 32, 64.
- **Same-protocol H2↔H2 / H3↔H3** on that shape is Titanium’s **best case**: with interception off, Titanium copies frames instead of decoding and re-encoding headers (peers do a full HTTP decode). Medals there are not the typical reverse-proxy job.
- **Typical reverse** is H1 TLS→H1 or H2→H1 (~1.2× YARP on Win/Linux tiny GET: 26,655 vs 22,712 on Windows, 38,559 vs 30,077 on Linux). With **larger bodies**, see [Heavier reverse](#user-content-heavier-reverse-workloads) (@ `edac0f82f`).
- **Adaptive pools, same caps.** TWP origin pools adapt from 1 connection under low concurrency up to 4 for HTTP/2 and HTTP/3 (`MaxOriginHttp2ConnectionsPerAuthority` and `MaxOriginQuicConnectionsPerAuthority`). That is the same idea as YARP `EnableMultipleHttp2Connections = true` and the per-worker pools in Envoy, NGINX, and HAProxy. The load generator uses one handler per client connection. The MITM relay stays at one origin connection.

## What the charts measure

The managed stacks (`Titanium.Tls` and `Titanium.Quic`) are the product default. Every future RPS run, and every chart on this page, uses that default on Windows, Linux, and macOS. A platform spotcheck (`SslStream` and MsQuic) uses the probe flag `--platform-stack` with the same pool caps. Those spotchecks are a **Platform/Managed** column (platform sustain divided by managed sustain) so a platform regression is visible without doubling the full matrix. The chart renderer keeps plotting the managed TWP bars.

## How to read the tables

- Bold RPS is **sustain** (last concurrency that still met error/latency SLOs). When peak differs, it appears in the same cell as `<sub>(peak N · …)</sub>` with memory/CPU. When sustain equals peak, peak is omitted. Footnotes also include microseconds of CPU per request when CPU was sampled.
- The MiB figure sums the sampled process tree (the proxy child and its descendants; origin-direct samples the origin child). Linux uses PSS from `smaps_rollup`, and falls back to VmRSS when that file is unavailable. macOS and Windows sum Working Set. It is a level during the measure window, not a delta over an idle baseline. Microseconds of CPU per request use `sample_cpu_count` from that same row (100% is the whole machine).
- 🥇 = best among OS-possible peers on that row (highest sustain RPS; on a tie, lower memory then lower CPU%). On 64 KiB and 256 KiB rows the medal follows goodput (sustain RPS × request and response bytes). On tiny Reverse that is Titanium / nginx / YARP (plus HAProxy / Envoy on Linux/macOS). The same rule applies to heavier reverse, architecture-sensitive, TLS-cost, gRPC, and WebSocket peer tables. Gold on tiny GET is that frame-copy best case, not “Titanium is 1.7× on all reverse.” For larger-body H2→H2, see the [heavier tables](#user-content-heavier-reverse-workloads).
- **MITM** is published on Linux only (Titanium-only, no peer medal). **Lite÷Reverse** / **Full÷Reverse** = Titanium MITM sustain ÷ Titanium reverse sustain on the same Client×Origin pair — the overhead of decrypting and intercepting versus bare reverse, not versus nginx or YARP.
- *Not possible* = cannot do that path. *Not measured* = path exists but no published number yet. When every row would be *Not possible* for a peer, that column is omitted and a note above the table explains why.
- **†** marks an `exotic`-tier row: one repeat at c=64, not the median of 3 `core` repeats. Read those cells as directional evidence and prefer the ratio columns over absolute RPS.

## Contents

- [Why this comparison is fair](#user-content-why-this-comparison-is-fair)
- [What the charts measure](#user-content-what-the-charts-measure)
- [How to read the tables](#user-content-how-to-read-the-tables)
- [Measurement environment](#user-content-measurement-environment)
    - [Windows (GitHub-hosted `windows-latest`)](#user-content-windows-github-hosted-windows-latest)
    - [Linux (GitHub-hosted `ubuntu-26.04`)](#user-content-linux-github-hosted-ubuntu-2604)
    - [macOS (GitHub-hosted `macos-15`, Apple Silicon)](#user-content-macos-github-hosted-macos-15-apple-silicon)
    - [Saturation control](#user-content-saturation-control)
- [Windows — Titanium vs nginx vs HAProxy vs Envoy vs YARP](#user-content-windows--titanium-vs-nginx-vs-haproxy-vs-envoy-vs-yarp)
- [Linux — Titanium vs nginx vs HAProxy vs Envoy vs YARP](#user-content-linux--titanium-vs-nginx-vs-haproxy-vs-envoy-vs-yarp)
- [macOS — Titanium vs nginx vs HAProxy vs Envoy vs YARP](#user-content-macos--titanium-vs-nginx-vs-haproxy-vs-envoy-vs-yarp)
- [Editions (CLI / Plus / Intercept)](#user-content-editions-cli--plus--intercept)
- [Heavier reverse workloads](#user-content-heavier-reverse-workloads)
- [Unary gRPC (H2 TLS)](#user-content-unary-grpc-h2-tls)
- [Unary gRPC (H2 TLS → h2c)](#user-content-unary-grpc-h2-tls--h2c)
- [WebSocket (H1 TLS → H1 TLS)](#user-content-websocket-h1-tls--h1-tls)
- [WebSocket (H2 TLS 8441 → H1)](#user-content-websocket-h2-tls-8441--h1)
- [Other measurements](#user-content-other-measurements)
- [Raising limits on large hosts](#user-content-raising-limits-on-large-hosts)
- [Maintainer notes](#user-content-maintainer-notes)

## Measurement environment

All three OS use public-repo GitHub-hosted runners: **Windows / Linux** at **4 vCPU / 16 GiB / 14 GB SSD**, **macOS** at **`macos-15` Apple Silicon (M1) 3-core / 7 GB** (pinned, not `macos-latest`). macOS is Apple Silicon because that is what Mac users run today; the runner sizes differ, which is fine because we compare products within an OS. Same harness knobs: warmup 2s / measure 8s. The headline `core` tier ramps 16 and 64 with a median of **3** repeats; the `exotic` tail takes a single repeat at c = 64 and is marked **†**; the saturation mode keeps 8, 16, 32, 64. Prefer Titanium÷YARP / Titanium÷nginx ratios over absolute RPS.

HTTP/2 and HTTP/3 open `min(concurrency, max(4 × cores, 16))` client connections, one `SocketsHttpHandler` each. On the 4 vCPU runners that is 8, 16, 16, and 16 connections at c = 8, 16, 32, 64. HTTP/1 stays one connection per in-flight request. The generator is in-process .NET `SocketsHttpHandler` on the same machine as the origin and the proxy. Client, origin, and proxy share those cores, so the proxy's CPU share stays below a full box.

nginx TCP and TLS `listen` lines use `reuseport`. Linux and Windows keep `worker_processes auto`. macOS stays `worker_processes 1`. HAProxy `nbthread` and Envoy `--concurrency` stay at the processor count.

Large-body flow control is the same class on every peer: nginx `http2_chunk_size 16k`; HAProxy `tune.bufsize 65536` and `tune.h2.initial-window-size 65536`; Envoy stream window 65535 bytes and connection window 1 MiB. Titanium's defaults stay a 65535-byte connection window and a 16384-byte max frame.

Cells for 64 KiB and 256 KiB bodies include goodput (MiB/s) and microseconds of CPU per request. Those rows are ranked on goodput. Smaller bodies stay ranked on RPS.

On the Linux H2 TLS→H1 plain row at c=64 (16 connections, @ `edac0f82f`), proxy CPU was about **39%** for nginx, **40%** for HAProxy, and **49%** for Envoy. Windows nginx on the same H2 client shape stayed near **25%** (one core). That measured shape is the one published here.

Cool-paired Windows laptop numbers are for validating a change before CI; they are not publishable and must not be mixed into the tables below.

### Windows (GitHub-hosted `windows-latest`)

|||
|---|---|
| OS | Windows Server (GitHub-hosted `windows-latest`) |
| CPU | **4** logical processors |
| RAM | **16** GiB |
| Runtime | .NET **11.0.0** (net10.0 IL; `DOTNET_ROLL_FORWARD=LatestMajor`) |
| nginx | nginx/Windows **1.31.3** (same-OS only; no QUIC) |
| HAProxy | *Not possible* on Windows (no official port) |
| Envoy | *Not possible* on Windows (upstream discontinued Windows builds) |
| YARP | Yarp.ReverseProxy **2.3.0** |
| Harness | RpsLoadProbe Release; median of 3 repeats |

### Linux (GitHub-hosted `ubuntu-26.04`)

|||
|---|---|
| OS | Ubuntu **26.04.1** LTS (pinned `ubuntu-26.04`, not `ubuntu-latest`) |
| CPU | **4** logical processors (AMD EPYC) |
| RAM | **16** GiB |
| Runtime | .NET **11.0.0** (net10.0 IL; `DOTNET_ROLL_FORWARD=LatestMajor`) |
| nginx | nginx/**1.31.9** (nginx.org mainline, `--with-http_v3_module`) |
| HAProxy | HAProxy **3.2.23** built with `USE_QUIC` (GHA) |
| Envoy | pinned GitHub release static binary **1.36.7** (HTTP/3 compiled in) |
| YARP | Yarp.ReverseProxy **2.3.0** |
| Harness | RpsLoadProbe Release; median of 3 repeats where noted |

### macOS (GitHub-hosted `macos-15`, Apple Silicon)

|||
|---|---|
| OS | macOS 15 (GitHub-hosted `macos-15`, Apple Silicon arm64) |
| CPU | **3** logical processors (Apple M1) |
| RAM | **7** GB |
| Runtime | .NET **11.0.0** (net10.0 IL; `DOTNET_ROLL_FORWARD=LatestMajor`) |
| nginx | Homebrew nginx **1.31.8** with `--with-http_v3_module` (workflow fails if missing) |
| HAProxy | Homebrew `haproxy` **3.4.7** with `USE_QUIC` (workflow fails if missing) |
| Envoy | Homebrew bottle **1.40.2** when present; else pinned darwin-arm64. HTTP/3 compiled in. |
| MsQuic | Homebrew `libmsquic` + `openssl@3` on `DYLD_LIBRARY_PATH` / `DYLD_FALLBACK_LIBRARY_PATH` (`QuicListener.IsSupported`) |
| YARP | Yarp.ReverseProxy **2.3.0** |
| Harness | RpsLoadProbe Release; median of 3 repeats where noted |

Use the pinned `macos-15` label (not `macos-latest`) so the image does not change between runs.

### Saturation control

Calibration for the shared 4 vCPU loopback shape: how close client + origin are to saturated before ranking reverse peers. Tiny keep-alive GET. Median of **3** repeats @ `edac0f82f` — [49080340085](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080340085). Warmup 2s / measure 8s; concurrency 8, 16, 32, 64. Block A **% of origin-HttpClient** uses median **peak** RPS. Blocks B/C use peer÷YARP / ÷nginx on median peak (not % of H1 origin). **RPS cells** embed median memory / CPU for the **proxy child** plus its **full descendant tree** (serve-proxy → nginx master → workers); origin-direct samples the **origin** child. Linux memory is PSS from `smaps_rollup` (VmRSS when that file is unavailable); macOS and Windows sum Working Set. Product matrices below use matched `dotnet-httpclient` only (not bombardier).


#### Block A — H1 plain

| Arm | Generator | Notes |
|---|---|---|
| `origin-direct` | `dotnet-httpclient` | No proxy — origin ceiling under the same client used for publishable ratios |
| `origin-direct-bombardier` | `bombardier` | External client check (CI installs bombardier) |
| `bare-reverse-http1` | `dotnet-httpclient` | Thin C# H1 reverse (`BareHttp1ReverseProxy`) — .NET runtime / loopback ceiling for a three-process reverse hop; **not** a product peer |
| `nginx-reverse-http1` / `yarp-reverse-http1` / `twp-reverse-http1` | `dotnet-httpclient` | Product peers (medals among these three only) |

**Windows** (`windows-latest`)

| Arm | Generator | RPS | % of origin-HttpClient |
|---|---|---:|---:|
| origin-direct | dotnet-httpclient | **108,498**<br><sub>(57 MiB / 49.8% CPU · 18.4 µs CPU/req)</sub> | **100.0%** |
| origin-direct-bombardier | bombardier | **83,802**<br><sub>(58 MiB / 35.8% CPU · 17.1 µs CPU/req)</sub> | **77.2%** |
| bare-reverse-http1 | dotnet-httpclient | **49,067**<br><sub>(60 MiB / 48.2% CPU · 39.3 µs CPU/req)</sub> | **45.2%** |
| nginx-reverse-http1 | dotnet-httpclient | **39,140**<br><sub>(128 MiB / 24.8% CPU · 25.4 µs CPU/req)</sub> | **36.1%** |
| yarp-reverse-http1 | dotnet-httpclient | **48,032**<br><sub>(96 MiB / 49.5% CPU · 41.2 µs CPU/req)</sub> | **44.3%** |
| twp-reverse-http1 | dotnet-httpclient | 🥇 **51,219**<br><sub>(68 MiB / 45.9% CPU · 35.8 µs CPU/req)</sub> | **47.2%** |

**Linux** (`ubuntu-26.04`)

| Arm | Generator | RPS | % of origin-HttpClient |
|---|---|---:|---:|
| origin-direct | dotnet-httpclient | **128,206**<br><sub>(49 MiB / 41.5% CPU · 13.0 µs CPU/req)</sub> | **100.0%** |
| origin-direct-bombardier | bombardier | **80,298**<br><sub>(49 MiB / 30.2% CPU · 15.1 µs CPU/req)</sub> | **62.6%** |
| bare-reverse-http1 | dotnet-httpclient | **52,787**<br><sub>(38 MiB / 35.3% CPU · 26.7 µs CPU/req)</sub> | **41.2%** |
| nginx-reverse-http1 | dotnet-httpclient | 🥇 **84,561**<br><sub>(33 MiB / 33.9% CPU · 16.1 µs CPU/req)</sub> | **66.0%** |
| yarp-reverse-http1 | dotnet-httpclient | **45,600**<br><sub>(83 MiB / 41.4% CPU · 36.3 µs CPU/req)</sub> | **35.6%** |
| twp-reverse-http1 | dotnet-httpclient | **58,826**<br><sub>(54 MiB / 38.1% CPU · 25.9 µs CPU/req)</sub> | **45.9%** |


**macOS** (`macos-15`, Apple Silicon)

| Arm | Generator | RPS | % of origin-HttpClient |
|---|---|---:|---:|
| origin-direct | dotnet-httpclient | **69,840**<br><sub>(92 MiB / 28.8% CPU · 12.4 µs CPU/req)</sub> | **100.0%** |
| origin-direct-bombardier | bombardier | **51,604**<br><sub>(92 MiB / 27.9% CPU · 16.2 µs CPU/req)</sub> | **73.9%** |
| bare-reverse-http1 | dotnet-httpclient | **29,980**<br><sub>(78 MiB / 22.4% CPU · 22.5 µs CPU/req)</sub> | **42.9%** |
| nginx-reverse-http1 | dotnet-httpclient | **37,220**<br><sub>(69 MiB / 11.9% CPU · 9.6 µs CPU/req)</sub> | **53.3%** |
| yarp-reverse-http1 | dotnet-httpclient | **22,593**<br><sub>(141 MiB / 38.3% CPU · 50.8 µs CPU/req)</sub> | **32.3%** |
| twp-reverse-http1 | dotnet-httpclient | 🥇 **49,329**<br><sub>(95 MiB / 23.4% CPU · 14.2 µs CPU/req)</sub> | **70.6%** |

On this macOS run `origin-direct` was **28.8%** CPU, so the % of origin-HttpClient column is not a ceiling when that CPU is near idle. Rank those Mac peers by RPS.

Reverse peers on Block A @ `edac0f82f`: Windows TWP is **47.2%** of origin-direct and Linux TWP is **45.9%**. Prefer the **%** column over absolute RPS across runs. Bare and origin-direct are controls (not medal peers).

#### Block B — H2 TLS→H1

Peer ratios (÷YARP / ÷nginx) on median peak; **RPS cells** embed `(MiB / CPU%)`.

**Windows** (`windows-latest`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | **28,029**<br><sub>(145 MiB / 24.7% CPU · 35.3 µs CPU/req)</sub> | **0.48×** | **1.00×** |
| yarp-reverse-http2 | dotnet-httpclient | **58,554**<br><sub>(110 MiB / 49.7% CPU · 34.0 µs CPU/req)</sub> | **1.00×** | **2.09×** |
| twp-reverse-http2-cleartext | dotnet-httpclient | 🥇 **67,768**<br><sub>(115 MiB / 47.1% CPU · 27.8 µs CPU/req)</sub> | **1.16×** | **2.42×** |

**Linux** (`ubuntu-26.04`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | 🥇 **59,850**<br><sub>(41 MiB / 34.2% CPU · 22.9 µs CPU/req)</sub> | **1.40×** | **1.00×** |
| yarp-reverse-http2 | dotnet-httpclient | **42,646**<br><sub>(98 MiB / 42.3% CPU · 39.7 µs CPU/req)</sub> | **1.00×** | **0.71×** |
| twp-reverse-http2-cleartext | dotnet-httpclient | **57,375**<br><sub>(101 MiB / 36.0% CPU · 25.1 µs CPU/req)</sub> | **1.35×** | **0.96×** |

**macOS** (`macos-15`, Apple Silicon)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | **11,539**<br><sub>(84 MiB / 15.7% CPU · 40.7 µs CPU/req)</sub> | — | **1.00×** |
| yarp-reverse-http2 | dotnet-httpclient | **8,744**<br><sub>(152 MiB / 32.8% CPU · 112.4 µs CPU/req)</sub> | — | **0.00×** |
| twp-reverse-http2-cleartext | dotnet-httpclient | 🥇 **14,478**<br><sub>(151 MiB / 17.5% CPU · 36.3 µs CPU/req)</sub> | — | **1.25×** |
#### Block C — H3→H1

Same layout as Block B. Requires QuicListener. nginx needs `http_v3_module` (Windows nginx has no QUIC). HAProxy needs `USE_QUIC` (GHA Linux/macOS require it). Envoy 1.20+ includes HTTP/3.

Medals are nginx / YARP / Titanium only, from the same run as Blocks A and B ([49080340085](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080340085)).

**Windows** (`windows-latest`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http3-cleartext | dotnet-httpclient | *Not possible (no QUIC)* | — | — |
| yarp-reverse-http3-cleartext | dotnet-httpclient | **20,055**<br><sub>(171 MiB / 48.2% CPU · 96.1 µs CPU/req)</sub> | **1.00×** | — |
| twp-reverse-http3-cleartext | dotnet-httpclient | 🥇 **37,107**<br><sub>(100 MiB / 43.9% CPU · 47.3 µs CPU/req)</sub> | **1.85×** | — |

**Linux** (`ubuntu-26.04`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http3-cleartext | dotnet-httpclient | 🥇 **43,515**<br><sub>(43 MiB / 23.5% CPU · 21.6 µs CPU/req)</sub> | **2.04×** | **1.00×** |
| yarp-reverse-http3-cleartext | dotnet-httpclient | **21,328**<br><sub>(156 MiB / 45.7% CPU · 85.6 µs CPU/req)</sub> | **1.00×** | **0.49×** |
| twp-reverse-http3-cleartext | dotnet-httpclient | **33,679**<br><sub>(99 MiB / 32.7% CPU · 38.8 µs CPU/req)</sub> | **1.58×** | **0.77×** |

**macOS** (`macos-15`, Apple Silicon)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http3-cleartext | dotnet-httpclient | **13,494**<br><sub>(88 MiB / 15.0% CPU · 33.3 µs CPU/req)</sub> | **0.92×** | **1.00×** |
| yarp-reverse-http3-cleartext | dotnet-httpclient | **14,603**<br><sub>(197 MiB / 31.8% CPU · 65.2 µs CPU/req)</sub> | **1.00×** | **1.08×** |
| twp-reverse-http3-cleartext | dotnet-httpclient | 🥇 **16,564**<br><sub>(121 MiB / 22.3% CPU · 40.4 µs CPU/req)</sub> | **1.13×** | **1.23×** |

## Windows — Titanium vs nginx vs HAProxy vs Envoy vs YARP

Client / origin: HTTP version and whether TLS is used (`plain` = cleartext, `TLS` = encrypted, `QUIC` = HTTP/3).

### Reverse

Median of **3 repeats** on `windows-latest` (4 vCPU / 16 GiB). Bare reverse 5×5 @ `edac0f82f` — `compare-product` [49080329699](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080329699). Warmup 2s / measure 8s; tier `core` runs concurrency 16 and 64 (median of 3); tier `exotic` rows (marked †) run one repeat at c=64. Prefer TWP÷peer ratios over absolute RPS. **RPS cells** include median memory / CPU at the peak-RPS step as `<br><sub>(MiB / CPU%)</sub>` (Linux PSS; macOS and Windows Working Set). nginx terminate peers use `keepalive 256` + streaming buffers. **HAProxy / Envoy are Linux-only peers** (no official Windows port). Cool-paired laptop numbers are for pre-CI validation only and are not published. Product 5×5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) — see [Why this comparison is fair](#user-content-why-this-comparison-is-fair).

**Load generators:** Reverse inbound H3 arms use **`dotnet-httpclient`** (`http_version=3.0`, `RequestVersionExact`). nginx/Windows is same-OS only (no QUIC). HAProxy/Envoy are Linux-only terminate peers.

| Client | Origin | TWP | nginx | YARP |
|---|---|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | 🥇 **30,800**<br><sub>(72 MiB / 43.9% CPU · 57.0 µs CPU/req)</sub> | **25,912**<br><sub>(129 MiB / 24.7% CPU · 38.1 µs CPU/req)</sub> | **25,612**<br><sub>(92 MiB / 51.5% CPU · 80.4 µs CPU/req)</sub> |
| HTTP/1 · plain † | HTTP/1 · TLS | **21,195**<br><sub>(85 MiB / 30.5% CPU · 57.5 µs CPU/req)</sub> | 🥇 **21,403**<br><sub>(140 MiB / 24.7% CPU · 46.2 µs CPU/req)</sub> | **16,218**<br><sub>(101 MiB / 44.9% CPU · 110.8 µs CPU/req)</sub> |
| HTTP/1 · plain † | HTTP/2 · plain | 🥇 **31,417**<br><sub>(87 MiB / 34.9% CPU · 44.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **26,169**<br><sub>(110 MiB / 52% CPU · 79.5 µs CPU/req)</sub> |
| HTTP/1 · plain † | HTTP/2 · TLS | **35,380**<br><sub>(115 MiB / 34.8% CPU · 39.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **38,251**<br><sub>(111 MiB / 60.5% CPU · 63.2 µs CPU/req)</sub> |
| HTTP/1 · plain † | HTTP/3 · QUIC | 🥇 **11,900**<br><sub>(99 MiB / 38.2% CPU · 128.3 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **6,732**<br><sub>(112 MiB / 46.6% CPU · 276.9 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · plain | 🥇 **26,655**<br><sub>(89 MiB / 44.3% CPU · 66.4 µs CPU/req)</sub> | **17,523**<br><sub>(145 MiB / 24.5% CPU · 56.0 µs CPU/req)</sub> | **22,712**<br><sub>(113 MiB / 49.3% CPU · 86.8 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · TLS | 🥇 **20,032**<br><sub>(92 MiB / 39.9% CPU · 79.7 µs CPU/req)</sub> | **10,433**<br><sub>(147 MiB / 24.4% CPU · 93.6 µs CPU/req)</sub> | **17,848**<br><sub>(114 MiB / 50% CPU · 112.2 µs CPU/req)</sub> |
| HTTP/1 · TLS † | HTTP/2 · plain | 🥇 **18,569**<br><sub>(114 MiB / 24% CPU · 51.8 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **17,870**<br><sub>(116 MiB / 51.3% CPU · 114.8 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/2 · TLS | 🥇 **35,602**<br><sub>(138 MiB / 47.1% CPU · 52.9 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **31,889**<br><sub>(112 MiB / 54.5% CPU · 68.4 µs CPU/req)</sub> |
| HTTP/1 · TLS † | HTTP/3 · QUIC | 🥇 **12,396**<br><sub>(117 MiB / 39.1% CPU · 126.1 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **8,740**<br><sub>(115 MiB / 54.9% CPU · 251.2 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **30,750**<br><sub>(94 MiB / 43% CPU · 56.0 µs CPU/req)</sub> | **11,478**<br><sub>(130 MiB / 24.7% CPU · 86.1 µs CPU/req)</sub> | **26,753**<br><sub>(104 MiB / 53.5% CPU · 80.0 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/1 · TLS | 🥇 **40,422**<br><sub>(122 MiB / 41.5% CPU · 41.0 µs CPU/req)</sub> | **18,795**<br><sub>(141 MiB / 24.6% CPU · 52.3 µs CPU/req)</sub> | **28,309**<br><sub>(108 MiB / 54.8% CPU · 77.4 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/2 · plain | 🥇 **69,213**<br><sub>(102 MiB / 35.1% CPU · 20.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **43,354**<br><sub>(101 MiB / 58.5% CPU · 54.0 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/2 · TLS | 🥇 **86,460**<br><sub>(112 MiB / 37.9% CPU · 17.5 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **56,152**<br><sub>(118 MiB / 52.5% CPU · 37.4 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/3 · QUIC | 🥇 **19,792**<br><sub>(132 MiB / 54.8% CPU · 110.8 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **15,689**<br><sub>(119 MiB / 62.6% CPU · 159.5 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | 🥇 **42,203**<br><sub>(111 MiB / 41.1% CPU · 39.0 µs CPU/req)</sub> | **20,126**<br><sub>(145 MiB / 24.6% CPU · 48.8 µs CPU/req)</sub> | **36,854**<br><sub>(111 MiB / 49% CPU · 53.2 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · TLS | 🥇 **25,962**<br><sub>(114 MiB / 42.5% CPU · 65.4 µs CPU/req)</sub> | **7,654**<br><sub>(148 MiB / 24.7% CPU · 129.3 µs CPU/req)</sub> | **22,102**<br><sub>(117 MiB / 53.1% CPU · 96.1 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | 🥇 **71,750**<br><sub>(116 MiB / 35.6% CPU · 19.9 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **53,895**<br><sub>(113 MiB / 52.9% CPU · 39.3 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **88,910**<br><sub>(116 MiB / 36.9% CPU · 16.6 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **70,894**<br><sub>(116 MiB / 49.6% CPU · 28.0 µs CPU/req)</sub> |
| HTTP/2 · TLS † | HTTP/3 · QUIC | 🥇 **24,217**<br><sub>(143 MiB / 58.5% CPU · 96.7 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **19,312**<br><sub>(121 MiB / 62.9% CPU · 130.4 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **38,109**<br><sub>(104 MiB / 43.3% CPU · 45.4 µs CPU/req)</sub> | *Not possible (no QUIC)* | **18,851**<br><sub>(157 MiB / 49.8% CPU · 105.7 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **26,034**<br><sub>(98 MiB / 40.2% CPU · 61.7 µs CPU/req)</sub> | *Not possible (no QUIC)* | **10,336**<br><sub>(162 MiB / 52.8% CPU · 204.2 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/2 · plain | 🥇 **24,160**<br><sub>(123 MiB / 53.9% CPU · 89.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **7,972**<br><sub>(155 MiB / 61% CPU · 306.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **21,182**<br><sub>(117 MiB / 40.9% CPU · 77.2 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **16,284**<br><sub>(163 MiB / 45.8% CPU · 112.4 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/3 · QUIC | 🥇 **19,867**<br><sub>(106 MiB / 44% CPU · 88.5 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **10,548**<br><sub>(162 MiB / 51.2% CPU · 194.1 µs CPU/req)</sub> |

## Linux — Titanium vs nginx vs HAProxy vs Envoy vs YARP

### Reverse

Median of **3 repeats** on `ubuntu-26.04` (4 vCPU / 16 GiB). Bare reverse 5×5 @ `edac0f82f` — `compare-product` [49080329699](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080329699). Warmup 2s / measure 8s; tier `core` runs concurrency 16 and 64 (median of 3); tier `exotic` rows (marked †) run one repeat at c=64. **Linux nginx is the authoritative nginx baseline.** HAProxy (3.2 `USE_QUIC`) and Envoy (GitHub release, HTTP/3 compiled in) run on the same loopback shape as nginx/YARP. nginx terminate peers use `keepalive 256` + streaming buffers. The RPS workflow installs nginx.org mainline (`http_v3_module`), a QUIC-enabled HAProxy, Envoy, and `libmsquic`. Prefer ratios over absolute RPS. Product 5×5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) — see [Why this comparison is fair](#user-content-why-this-comparison-is-fair).

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | **36,068**<br><sub>(55 MiB / 40.5% CPU · 44.9 µs CPU/req)</sub> | 🥇 **40,728**<br><sub>(32 MiB / 39.6% CPU · 38.9 µs CPU/req)</sub> | **36,346**<br><sub>(35 MiB / 43.8% CPU · 48.2 µs CPU/req)</sub> | **19,164**<br><sub>(79 MiB / 61.4% CPU · 128.2 µs CPU/req)</sub> | **26,475**<br><sub>(75 MiB / 46.5% CPU · 70.3 µs CPU/req)</sub> |
| HTTP/1 · plain † | HTTP/1 · TLS | **35,811**<br><sub>(77 MiB / 27.8% CPU · 31.0 µs CPU/req)</sub> | 🥇 **59,376**<br><sub>(38 MiB / 37% CPU · 24.9 µs CPU/req)</sub> | **48,458**<br><sub>(39 MiB / 36.4% CPU · 30.1 µs CPU/req)</sub> | **38,049**<br><sub>(81 MiB / 44.1% CPU · 46.4 µs CPU/req)</sub> | **33,821**<br><sub>(82 MiB / 46.9% CPU · 55.5 µs CPU/req)</sub> |
| HTTP/1 · plain † | HTTP/2 · plain | **23,483**<br><sub>(72 MiB / 32.7% CPU · 55.6 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **23,939**<br><sub>(36 MiB / 37.8% CPU · 63.2 µs CPU/req)</sub> | **18,558**<br><sub>(80 MiB / 50.9% CPU · 109.7 µs CPU/req)</sub> | **18,326**<br><sub>(88 MiB / 48% CPU · 104.9 µs CPU/req)</sub> |
| HTTP/1 · plain † | HTTP/2 · TLS | **37,655**<br><sub>(104 MiB / 30.2% CPU · 32.1 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **59,299**<br><sub>(40 MiB / 31.9% CPU · 21.5 µs CPU/req)</sub> | **36,182**<br><sub>(80 MiB / 46.1% CPU · 50.9 µs CPU/req)</sub> | **35,845**<br><sub>(95 MiB / 50.5% CPU · 56.4 µs CPU/req)</sub> |
| HTTP/1 · plain † | HTTP/3 · QUIC | 🥇 **10,913**<br><sub>(89 MiB / 43% CPU · 157.6 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **10,147**<br><sub>(83 MiB / 55.4% CPU · 218.5 µs CPU/req)</sub> | **9,868**<br><sub>(96 MiB / 50.1% CPU · 203.2 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · plain | **38,559**<br><sub>(76 MiB / 38% CPU · 39.5 µs CPU/req)</sub> | 🥇 **46,024**<br><sub>(41 MiB / 39.4% CPU · 34.3 µs CPU/req)</sub> | **42,025**<br><sub>(48 MiB / 43.4% CPU · 41.3 µs CPU/req)</sub> | **27,089**<br><sub>(85 MiB / 56.8% CPU · 83.8 µs CPU/req)</sub> | **30,077**<br><sub>(93 MiB / 45.2% CPU · 60.1 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · TLS | **53,260**<br><sub>(90 MiB / 36.9% CPU · 27.7 µs CPU/req)</sub> | 🥇 **63,952**<br><sub>(44 MiB / 35.2% CPU · 22.0 µs CPU/req)</sub> | **55,660**<br><sub>(50 MiB / 38.5% CPU · 27.6 µs CPU/req)</sub> | **37,099**<br><sub>(85 MiB / 52.3% CPU · 56.4 µs CPU/req)</sub> | **37,954**<br><sub>(97 MiB / 44% CPU · 46.4 µs CPU/req)</sub> |
| HTTP/1 · TLS † | HTTP/2 · plain | **15,428**<br><sub>(101 MiB / 30.2% CPU · 78.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **18,168**<br><sub>(48 MiB / 37.6% CPU · 82.9 µs CPU/req)</sub> | **16,603**<br><sub>(85 MiB / 53.5% CPU · 128.8 µs CPU/req)</sub> | **10,441**<br><sub>(115 MiB / 52.8% CPU · 202.4 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/2 · TLS | 🥇 **28,781**<br><sub>(111 MiB / 39.5% CPU · 54.8 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **24,389**<br><sub>(48 MiB / 45.9% CPU · 75.3 µs CPU/req)</sub> | **17,851**<br><sub>(84 MiB / 59.5% CPU · 133.4 µs CPU/req)</sub> | **22,980**<br><sub>(97 MiB / 45.4% CPU · 78.9 µs CPU/req)</sub> |
| HTTP/1 · TLS † | HTTP/3 · QUIC | **13,562**<br><sub>(95 MiB / 38.8% CPU · 114.3 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | 🥇 **14,543**<br><sub>(87 MiB / 46.5% CPU · 127.8 µs CPU/req)</sub> | **11,770**<br><sub>(111 MiB / 53.4% CPU · 181.4 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | **37,121**<br><sub>(89 MiB / 38.3% CPU · 41.3 µs CPU/req)</sub> | **30,920**<br><sub>(33 MiB / 47.3% CPU · 61.1 µs CPU/req)</sub> | 🥇 **37,769**<br><sub>(35 MiB / 43.9% CPU · 46.5 µs CPU/req)</sub> | **19,632**<br><sub>(80 MiB / 64.9% CPU · 132.2 µs CPU/req)</sub> | **29,557**<br><sub>(81 MiB / 46.3% CPU · 62.6 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/1 · TLS | 🥇 **51,661**<br><sub>(101 MiB / 34.1% CPU · 26.4 µs CPU/req)</sub> | **46,453**<br><sub>(39 MiB / 43.1% CPU · 37.1 µs CPU/req)</sub> | **49,470**<br><sub>(39 MiB / 36.5% CPU · 29.6 µs CPU/req)</sub> | **43,315**<br><sub>(81 MiB / 47.9% CPU · 44.3 µs CPU/req)</sub> | **35,530**<br><sub>(86 MiB / 48.8% CPU · 55.0 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/2 · plain | 🥇 **53,483**<br><sub>(72 MiB / 31.3% CPU · 23.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **35,896**<br><sub>(36 MiB / 41.5% CPU · 46.2 µs CPU/req)</sub> | **23,933**<br><sub>(79 MiB / 60.1% CPU · 100.5 µs CPU/req)</sub> | **25,018**<br><sub>(88 MiB / 57.7% CPU · 92.3 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/2 · TLS | 🥇 **71,380**<br><sub>(82 MiB / 31.2% CPU · 17.5 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **58,936**<br><sub>(40 MiB / 31.3% CPU · 21.3 µs CPU/req)</sub> | **41,771**<br><sub>(79 MiB / 48.4% CPU · 46.4 µs CPU/req)</sub> | **36,538**<br><sub>(87 MiB / 51% CPU · 55.8 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/3 · QUIC | **14,537**<br><sub>(115 MiB / 56.5% CPU · 155.4 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **10,228**<br><sub>(82 MiB / 55.8% CPU · 218.3 µs CPU/req)</sub> | 🥇 **14,969**<br><sub>(104 MiB / 54.8% CPU · 146.3 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | **58,531**<br><sub>(117 MiB / 37.6% CPU · 25.7 µs CPU/req)</sub> | **55,318**<br><sub>(40 MiB / 39.4% CPU · 28.5 µs CPU/req)</sub> | 🥇 **59,120**<br><sub>(46 MiB / 39.7% CPU · 26.9 µs CPU/req)</sub> | **49,186**<br><sub>(85 MiB / 48.8% CPU · 39.7 µs CPU/req)</sub> | **48,885**<br><sub>(88 MiB / 40% CPU · 32.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · TLS | 🥇 **59,038**<br><sub>(116 MiB / 35.8% CPU · 24.2 µs CPU/req)</sub> | **58,145**<br><sub>(44 MiB / 34.3% CPU · 23.6 µs CPU/req)</sub> | **58,387**<br><sub>(49 MiB / 36% CPU · 24.6 µs CPU/req)</sub> | **38,098**<br><sub>(86 MiB / 52.8% CPU · 55.5 µs CPU/req)</sub> | **42,202**<br><sub>(95 MiB / 42.8% CPU · 40.6 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | 🥇 **50,609**<br><sub>(98 MiB / 31.4% CPU · 24.8 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **29,750**<br><sub>(46 MiB / 45.6% CPU · 61.4 µs CPU/req)</sub> | **22,557**<br><sub>(84 MiB / 60.9% CPU · 107.9 µs CPU/req)</sub> | **36,226**<br><sub>(96 MiB / 43.4% CPU · 47.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **66,120**<br><sub>(114 MiB / 31.5% CPU · 19.1 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **41,652**<br><sub>(46 MiB / 44.4% CPU · 42.6 µs CPU/req)</sub> | **36,767**<br><sub>(84 MiB / 55.2% CPU · 60.1 µs CPU/req)</sub> | **44,964**<br><sub>(93 MiB / 40.9% CPU · 36.3 µs CPU/req)</sub> |
| HTTP/2 · TLS † | HTTP/3 · QUIC | 🥇 **14,408**<br><sub>(126 MiB / 52.7% CPU · 146.3 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **9,531**<br><sub>(87 MiB / 52.4% CPU · 219.8 µs CPU/req)</sub> | **12,865**<br><sub>(100 MiB / 59.2% CPU · 183.9 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | **21,822**<br><sub>(95 MiB / 36.8% CPU · 67.4 µs CPU/req)</sub> | 🥇 **25,364**<br><sub>(42 MiB / 32.2% CPU · 50.8 µs CPU/req)</sub> | **24,511**<br><sub>(51 MiB / 36% CPU · 58.8 µs CPU/req)</sub> | **8,553**<br><sub>(90 MiB / 61.6% CPU · 288.0 µs CPU/req)</sub> | **14,127**<br><sub>(139 MiB / 48.8% CPU · 138.3 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | **34,318**<br><sub>(97 MiB / 32.6% CPU · 38.0 µs CPU/req)</sub> | 🥇 **42,147**<br><sub>(47 MiB / 25% CPU · 23.8 µs CPU/req)</sub> | **40,311**<br><sub>(53 MiB / 29.4% CPU · 29.2 µs CPU/req)</sub> | **16,790**<br><sub>(91 MiB / 52.2% CPU · 124.5 µs CPU/req)</sub> | **21,077**<br><sub>(147 MiB / 47.8% CPU · 90.8 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/2 · plain | **22,196**<br><sub>(98 MiB / 48.3% CPU · 87.0 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **32,261**<br><sub>(51 MiB / 26% CPU · 32.3 µs CPU/req)</sub> | **16,947**<br><sub>(90 MiB / 52.6% CPU · 124.2 µs CPU/req)</sub> | **14,644**<br><sub>(145 MiB / 58.7% CPU · 160.2 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | **32,841**<br><sub>(100 MiB / 36.2% CPU · 44.1 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **32,938**<br><sub>(52 MiB / 36.2% CPU · 43.9 µs CPU/req)</sub> | **16,337**<br><sub>(90 MiB / 58.8% CPU · 143.9 µs CPU/req)</sub> | **24,044**<br><sub>(143 MiB / 46.8% CPU · 77.8 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/3 · QUIC | 🥇 **21,624**<br><sub>(93 MiB / 37.2% CPU · 68.7 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **8,865**<br><sub>(90 MiB / 52.4% CPU · 236.5 µs CPU/req)</sub> | **18,043**<br><sub>(148 MiB / 43.2% CPU · 95.9 µs CPU/req)</sub> |

### MITM (TWP only)

Same Client×Origin wires with interception on (`compare-product` [49080329699](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080329699)). **Lite** = no-op handlers (unchanged-lite finish). **Full** = append-only header mutation (harness: one probe header each way; product: generic append-only relay via `MitmCompressedRelayHelper`). nginx/HAProxy/Envoy/YARP cannot MITM. **Lite÷Reverse** / **Full÷Reverse** vs bare reverse (**same job / comparison-group shard**). Completion gate: Lite ≥ **0.25×** and Full ≥ **0.25×** reverse sustain @ c=64 (median of 3 GHA runs); reverse TWP ÷ closest peer ≥ **0.40×**.

**v1 append-only relay (2026-08-27):** Pre-fix H2→H2 Full÷Reverse was **0.13–0.16×** ([32960766249](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32960766249)). Post-fix @ `df172718`: H2 plain→H2 plain Full **0.77–0.79×**, H3→H1 Full **0.91–0.93×**, all MITM arms ≥ **0.70×** on median of [33041445371](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33041445371), [33055267086](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33055267086), [33055272140](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33055272140).

**v2 drop-only + non-unique append (2026-08-27):** `MitmStaticRebuildHelper` rebuilds static HPACK/QPACK after 1–4 unique header drops; trailing non-unique appends stay on compressed relay. @ `41f4adee`: all MITM arms ≥ **0.70×** on GHA median ([33087088466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466), [33087091622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622), [33105885748](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33105885748) Linux; [33087085235](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087085235), [33087088466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466), [33087091622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622) Windows). H2 plain→H2 plain Full **0.77–0.79×** (Win) / **0.78×** (Lin).

| Client | Origin | Lite sustain | Full sustain | Lite÷Reverse | Full÷Reverse |
|---|---|---:|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | **30,532**<br><sub>(70 MiB / 45.7% CPU · 59.9 µs CPU/req)</sub> | **29,388**<br><sub>(70 MiB / 45.2% CPU · 61.5 µs CPU/req)</sub> | **0.85×** | **0.81×** |
| HTTP/1 · plain † | HTTP/1 · TLS | **41,419**<br><sub>(98 MiB / 42.3% CPU · 40.8 µs CPU/req)</sub> | **41,683**<br><sub>(91 MiB / 42.5% CPU · 40.8 µs CPU/req)</sub> | **1.16×** | **1.16×** |
| HTTP/1 · plain † | HTTP/2 · plain | **27,468**<br><sub>(79 MiB / 51.2% CPU · 74.6 µs CPU/req)</sub> | **26,266**<br><sub>(80 MiB / 50.6% CPU · 77.0 µs CPU/req)</sub> | **1.17×** | **1.12×** |
| HTTP/1 · plain † | HTTP/2 · TLS | **44,892**<br><sub>(116 MiB / 47.2% CPU · 42.1 µs CPU/req)</sub> | **44,414**<br><sub>(121 MiB / 45.5% CPU · 41.0 µs CPU/req)</sub> | **1.19×** | **1.18×** |
| HTTP/1 · plain † | HTTP/3 · QUIC | **15,925**<br><sub>(102 MiB / 54.4% CPU · 136.5 µs CPU/req)</sub> | **15,838**<br><sub>(115 MiB / 55.8% CPU · 141.0 µs CPU/req)</sub> | **1.46×** | **1.45×** |
| HTTP/1 · TLS | HTTP/1 · plain | **36,065**<br><sub>(91 MiB / 42.1% CPU · 46.7 µs CPU/req)</sub> | **35,830**<br><sub>(93 MiB / 42.1% CPU · 47.0 µs CPU/req)</sub> | **0.94×** | **0.93×** |
| HTTP/1 · TLS | HTTP/1 · TLS | **48,570**<br><sub>(89 MiB / 40.6% CPU · 33.4 µs CPU/req)</sub> | **46,584**<br><sub>(90 MiB / 40.9% CPU · 35.1 µs CPU/req)</sub> | **0.91×** | **0.87×** |
| HTTP/1 · TLS † | HTTP/2 · plain | **20,037**<br><sub>(121 MiB / 52% CPU · 103.8 µs CPU/req)</sub> | **19,891**<br><sub>(117 MiB / 49.3% CPU · 99.1 µs CPU/req)</sub> | **1.3×** | **1.29×** |
| HTTP/1 · TLS | HTTP/2 · TLS | **23,975**<br><sub>(123 MiB / 41.9% CPU · 70.0 µs CPU/req)</sub> | **23,735**<br><sub>(119 MiB / 44.6% CPU · 75.2 µs CPU/req)</sub> | **0.83×** | **0.82×** |
| HTTP/1 · TLS † | HTTP/3 · QUIC | **21,390**<br><sub>(116 MiB / 53% CPU · 99.1 µs CPU/req)</sub> | **19,564**<br><sub>(122 MiB / 54.1% CPU · 110.7 µs CPU/req)</sub> | **1.58×** | **1.44×** |
| HTTP/2 · plain | HTTP/1 · plain | **30,711**<br><sub>(109 MiB / 47.8% CPU · 62.2 µs CPU/req)</sub> | **29,872**<br><sub>(105 MiB / 48.1% CPU · 64.4 µs CPU/req)</sub> | **0.83×** | **0.8×** |
| HTTP/2 · plain † | HTTP/1 · TLS | **40,387**<br><sub>(114 MiB / 43.9% CPU · 43.5 µs CPU/req)</sub> | **38,683**<br><sub>(114 MiB / 45.5% CPU · 47.1 µs CPU/req)</sub> | **0.78×** | **0.75×** |
| HTTP/2 · plain † | HTTP/2 · plain | **44,481**<br><sub>(90 MiB / 36.4% CPU · 32.8 µs CPU/req)</sub> | **43,744**<br><sub>(81 MiB / 37.3% CPU · 34.1 µs CPU/req)</sub> | **0.83×** | **0.82×** |
| HTTP/2 · plain † | HTTP/2 · TLS | **63,305**<br><sub>(89 MiB / 34.4% CPU · 21.7 µs CPU/req)</sub> | **60,686**<br><sub>(87 MiB / 34.8% CPU · 22.9 µs CPU/req)</sub> | **0.89×** | **0.85×** |
| HTTP/2 · plain † | HTTP/3 · QUIC | **16,062**<br><sub>(116 MiB / 55.5% CPU · 138.2 µs CPU/req)</sub> | **15,151**<br><sub>(125 MiB / 58.4% CPU · 154.1 µs CPU/req)</sub> | **1.1×** | **1.04×** |
| HTTP/2 · TLS | HTTP/1 · plain | **48,640**<br><sub>(122 MiB / 40.6% CPU · 33.4 µs CPU/req)</sub> | **48,051**<br><sub>(107 MiB / 40.3% CPU · 33.6 µs CPU/req)</sub> | **0.83×** | **0.82×** |
| HTTP/2 · TLS | HTTP/1 · TLS | **49,386**<br><sub>(141 MiB / 42.3% CPU · 34.2 µs CPU/req)</sub> | **48,123**<br><sub>(137 MiB / 42.1% CPU · 35.0 µs CPU/req)</sub> | **0.84×** | **0.82×** |
| HTTP/2 · TLS | HTTP/2 · plain | **47,050**<br><sub>(113 MiB / 36.4% CPU · 30.9 µs CPU/req)</sub> | **44,478**<br><sub>(119 MiB / 36.7% CPU · 33.0 µs CPU/req)</sub> | **0.93×** | **0.88×** |
| HTTP/2 · TLS | HTTP/2 · TLS | **58,633**<br><sub>(130 MiB / 34.7% CPU · 23.6 µs CPU/req)</sub> | **55,887**<br><sub>(126 MiB / 35.2% CPU · 25.2 µs CPU/req)</sub> | **0.89×** | **0.85×** |
| HTTP/2 · TLS † | HTTP/3 · QUIC | **14,805**<br><sub>(118 MiB / 56.1% CPU · 151.6 µs CPU/req)</sub> | **13,955**<br><sub>(129 MiB / 57.4% CPU · 164.6 µs CPU/req)</sub> | **1.03×** | **0.97×** |
| HTTP/3 · QUIC | HTTP/1 · plain | **19,260**<br><sub>(96 MiB / 41.5% CPU · 86.2 µs CPU/req)</sub> | **18,449**<br><sub>(95 MiB / 41.6% CPU · 90.2 µs CPU/req)</sub> | **0.88×** | **0.85×** |
| HTTP/3 · QUIC | HTTP/1 · TLS | **30,802**<br><sub>(106 MiB / 36.4% CPU · 47.3 µs CPU/req)</sub> | **30,525**<br><sub>(104 MiB / 36.4% CPU · 47.7 µs CPU/req)</sub> | **0.9×** | **0.89×** |
| HTTP/3 · QUIC † | HTTP/2 · plain | **21,975**<br><sub>(105 MiB / 50.1% CPU · 91.1 µs CPU/req)</sub> | **22,444**<br><sub>(104 MiB / 51.2% CPU · 91.3 µs CPU/req)</sub> | **0.99×** | **1.01×** |
| HTTP/3 · QUIC | HTTP/2 · TLS | **31,542**<br><sub>(107 MiB / 37.5% CPU · 47.5 µs CPU/req)</sub> | **30,792**<br><sub>(107 MiB / 36.7% CPU · 47.7 µs CPU/req)</sub> | **0.96×** | **0.94×** |
| HTTP/3 · QUIC | HTTP/3 · QUIC | **23,484**<br><sub>(96 MiB / 36.8% CPU · 62.6 µs CPU/req)</sub> | **22,918**<br><sub>(97 MiB / 36.8% CPU · 64.3 µs CPU/req)</sub> | **1.09×** | **1.06×** |

## macOS — Titanium vs nginx vs HAProxy vs Envoy vs YARP

### Reverse

Median of **3 repeats** on `macos-15` (Apple Silicon M1, 3-core / 7 GB). Bare reverse 5×5 @ `edac0f82f` — `compare-product` [49080329699](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080329699). Warmup 2s / measure 8s; tier `core` runs concurrency 16 and 64 (median of 3); tier `exotic` rows (marked †) run one repeat at c=64. Prefer TWP÷peer ratios over absolute RPS. **RPS cells** include median memory / CPU at the peak-RPS step as `<br><sub>(MiB / CPU%)</sub>` (Linux PSS; macOS and Windows Working Set). The RPS workflow installs Homebrew nginx (`http_v3_module`), Homebrew HAProxy with `USE_QUIC` (3.2 source fallback), Envoy (Homebrew bottle or pinned darwin-arm64 1.36.7), Homebrew `libmsquic` (+ `DYLD_*`), and YARP. Use the pinned `macos-15` label, not `macos-latest`. Product 5×5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) — see [Why this comparison is fair](#user-content-why-this-comparison-is-fair).

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | 🥇 **57,192**<br><sub>(95 MiB / 22.8% CPU · 12.0 µs CPU/req)</sub> | **56,693**<br><sub>(69 MiB / 25% CPU · 13.2 µs CPU/req)</sub> | **35,532**<br><sub>(92 MiB / 15.8% CPU · 13.4 µs CPU/req)</sub> | **26,108**<br><sub>(111 MiB / 43.6% CPU · 50.1 µs CPU/req)</sub> | **25,628**<br><sub>(139 MiB / 26.8% CPU · 31.4 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · plain † | HTTP/2 · plain | **8,832**<br><sub>(118 MiB / 26.2% CPU · 89.1 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **12,270**<br><sub>(99 MiB / 12.5% CPU · 30.6 µs CPU/req)</sub> | 🥇 **13,658**<br><sub>(112 MiB / 34.8% CPU · 76.5 µs CPU/req)</sub> | **9,387**<br><sub>(153 MiB / 37.2% CPU · 119.0 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · plain † | HTTP/3 · QUIC | **2,917**<br><sub>(140 MiB / 18.2% CPU · 187.6 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | 🥇 **6,010**<br><sub>(115 MiB / 29.5% CPU · 147.1 µs CPU/req)</sub> | **5,613**<br><sub>(156 MiB / 26.4% CPU · 141.4 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/2 · plain | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS † | HTTP/3 · QUIC | 🥇 **3,985**<br><sub>(135 MiB / 27.6% CPU · 207.6 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **0**<br><sub>(peak 4,681 · 125 MiB / 27.9% CPU)</sub> | **3,658**<br><sub>(169 MiB / 41.8% CPU · 342.9 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **30,831**<br><sub>(142 MiB / 25% CPU · 24.4 µs CPU/req)</sub> | **24,676**<br><sub>(71 MiB / 20.7% CPU · 25.1 µs CPU/req)</sub> | **30,452**<br><sub>(102 MiB / 28.4% CPU · 28.0 µs CPU/req)</sub> | **16,656**<br><sub>(112 MiB / 28.6% CPU · 51.6 µs CPU/req)</sub> | **17,802**<br><sub>(141 MiB / 31.2% CPU · 52.6 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · plain † | HTTP/2 · plain | 🥇 **20,623**<br><sub>(130 MiB / 21.5% CPU · 31.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **12,354**<br><sub>(100 MiB / 18.1% CPU · 43.9 µs CPU/req)</sub> | **13,607**<br><sub>(110 MiB / 29.3% CPU · 64.5 µs CPU/req)</sub> | **9,653**<br><sub>(149 MiB / 33.7% CPU · 104.6 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · plain † | HTTP/3 · QUIC | **3,686**<br><sub>(145 MiB / 23% CPU · 187.3 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | 🥇 **8,970**<br><sub>(115 MiB / 30.8% CPU · 102.9 µs CPU/req)</sub> | **6,213**<br><sub>(153 MiB / 36.4% CPU · 175.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/3 · QUIC | *Not measured* | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · plain | **8,117**<br><sub>(113 MiB / 15.7% CPU · 58.1 µs CPU/req)</sub> | 🥇 **16,152**<br><sub>(88 MiB / 16.4% CPU · 30.6 µs CPU/req)</sub> | **14,191**<br><sub>(107 MiB / 21% CPU · 44.5 µs CPU/req)</sub> | **7,788**<br><sub>(126 MiB / 41.5% CPU · 159.8 µs CPU/req)</sub> | **7,217**<br><sub>(195 MiB / 32.4% CPU · 134.6 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC † | HTTP/2 · plain | **6,287**<br><sub>(134 MiB / 35.4% CPU · 168.7 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **9,174**<br><sub>(111 MiB / 18.3% CPU · 59.8 µs CPU/req)</sub> | **6,757**<br><sub>(124 MiB / 39.5% CPU · 175.4 µs CPU/req)</sub> | **5,176**<br><sub>(188 MiB / 43.5% CPU · 252.2 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/3 · QUIC | 🥇 **10,905**<br><sub>(144 MiB / 25.6% CPU · 70.6 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **8,525**<br><sub>(123 MiB / 39.9% CPU · 140.3 µs CPU/req)</sub> | **9,667**<br><sub>(195 MiB / 25.6% CPU · 79.3 µs CPU/req)</sub> |

## Editions (CLI / Plus / Intercept)

**Note:** `twp-reverse-http1` and other library rows use Core with **probe-tuned** settings (no logging, no Via header, probe-warmed certs). Edition rows use `titanium run -c twp.yaml` **product defaults** — prefer the ÷baseline ratio column over absolute RPS. Inspector GUI is not spawnable in the harness; session-path overhead is `twp-cli-intercept-http1` (route `RequestHeaderSet` transform). Pre-origin Plus middleware (CIDR/WAF deny-list/JWT/rate-limit/cache) runs on H1 terminate-lite without `SessionEventArgs`; a cache hit skips the origin. WAF is split into two rows: `twp-cli-plus-waf-http1` is deny-list only (`waf.mode=off`, denyPaths that miss `/`); `twp-cli-plus-waf-screen-http1` turns screening on (`waf.mode=detect`, no denyPaths) so headers/cookies/small bodies force the session path. `twp-cli-extauth-http1` pays one allow subrequest per request. `twp-cli-plugin-dotnet-noop-http1` is route middleware whose .NET `PassthroughPlugin` only calls `next`. JWT caches successful bearer validations. CORS only adds response headers on the way out, so it stays on terminate-lite. Circuit breaker and idempotent retry have to see the request or the status code, so they stay on the session path and should land near the intercept row. Maintainer gate thresholds live under [Maintainer notes](#user-content-maintainer-notes).

Median of **3** repeats on `ubuntu-26.04`. Linux rows in this paste were re-measured @ `edac0f82f` (Actions [49086105657](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086105657) and [49086184405](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086184405)). 20 rows are tier `core` (median of 3); 21 rows marked † are tier `exotic` (one repeat at c=64). Warmup 2s / measure 8s; sustain = median peak RPS among SLO-pass steps @ **c=64**. **RPS cells** show sustain; `<sub>` holds peak (when higher) plus `(MiB / CPU%)`. The Gate column is that script's floor.

| Arm | Linux | Lin÷ | Gate |
|---|---:|---:|---|
| `twp-cli-reverse-http1` vs library | **70,885**<br><sub>(94 MiB / 39.2% CPU · 22.1 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-reverse-http1-tls` vs library TLS | **29,285**<br><sub>(120 MiB / 37.8% CPU · 51.7 µs CPU/req)</sub> | **1.04×** | ≥ **0.50×** |
| `twp-cli-reverse-http1-route` vs CLI | **54,692**<br><sub>(97 MiB / 39.8% CPU · 29.1 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-plus-base-http1` vs CLI | **66,667**<br><sub>(100 MiB / 39.2% CPU · 23.5 µs CPU/req)</sub> | **0.97×** | ≥ **0.50×** |
| `twp-cli-plus-cache-http1` (cold) vs CLI | **27,255**<br><sub>(114 MiB / 46.9% CPU · 68.8 µs CPU/req)</sub> | **0.75×** | ≥ **0.50×** |
| `twp-cli-intercept-http1` vs CLI | **34,784**<br><sub>(113 MiB / 40.1% CPU · 46.1 µs CPU/req)</sub> | **0.98×** | ≥ **0.50×** |
| `twp-cli-plus-waf-http1` vs CLI | **51,030**<br><sub>(175 MiB / 41.5% CPU · 32.6 µs CPU/req)</sub> | **0.96×** | ≥ **0.50×** |
| `twp-cli-plus-waf-screen-http1` vs CLI † | **44,869**<br><sub>(176 MiB / 40.6% CPU · 36.2 µs CPU/req)</sub> | **1.12×** | ≥ **0.50×** |
| `twp-cli-plus-cidr-http1` vs CLI | **46,016**<br><sub>(176 MiB / 42.2% CPU · 36.7 µs CPU/req)</sub> | **0.92×** | ≥ **0.50×** |
| `twp-cli-plus-jwt-http1` vs CLI | **28,976**<br><sub>(124 MiB / 45.8% CPU · 63.2 µs CPU/req)</sub> | **0.81×** | ≥ **0.50×** |
| `twp-cli-plus-ratelimit-http1` vs CLI | **33,532**<br><sub>(113 MiB / 44.3% CPU · 52.9 µs CPU/req)</sub> | **0.91×** | ≥ **0.50×** |
| `twp-cli-plus-fleet-ratelimit-http1` vs CLI † | **43,596**<br><sub>(182 MiB / 45.1% CPU · 41.4 µs CPU/req)</sub> | **1.20×** | ≥ **0.50×** |
| `twp-cli-plus-manager-agent-http1` vs CLI † | **54,859**<br><sub>(97 MiB / 41.2% CPU · 30.0 µs CPU/req)</sub> | **1.39×** | ≥ **0.50×** |
| `twp-cli-plus-resilience-http1` vs CLI | **68,699**<br><sub>(106 MiB / 40.0% CPU · 23.3 µs CPU/req)</sub> | **0.97×** | ≥ **0.50×** |
| `twp-cli-plus-discovery-file-http1` vs CLI † | **36,083**<br><sub>(99 MiB / 41.2% CPU · 45.7 µs CPU/req)</sub> | **1.50×** | ≥ **0.50×** |
| `twp-cli-plus-metrics-scrape-http1` vs CLI | **47,624**<br><sub>(103 MiB / 40.4% CPU · 33.9 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-plus-cache-hit-http1` vs cache cold | **57,134**<br><sub>(114 MiB / 47.2% CPU · 33.1 µs CPU/req)</sub> | **2.10×** | ≥ **0.50×** |
| `twp-cli-plus-cors-http1` vs CLI † | **29,426**<br><sub>(109 MiB / 46.9% CPU · 63.8 µs CPU/req)</sub> | **1.22×** | ≥ **0.50×** |
| `twp-cli-plus-circuit-http1` vs CLI † | **58,162**<br><sub>(184 MiB / 44.4% CPU · 30.5 µs CPU/req)</sub> | **1.18×** | ≥ **0.50×** |
| `twp-cli-plus-retry-http1` vs CLI † | **47,030**<br><sub>(184 MiB / 45.0% CPU · 38.3 µs CPU/req)</sub> | **1.23×** | ≥ **0.50×** |
| `twp-cli-extauth-http1` vs CLI | **21,806**<br><sub>(126 MiB / 45.9% CPU · 84.2 µs CPU/req)</sub> | **0.52×** | ≥ **0.50×** |
| `twp-cli-static-http1` vs CLI | **90,705**<br><sub>(108 MiB / 44.0% CPU · 19.4 µs CPU/req)</sub> | **1.81×** | ≥ **0.50×** |
| `twp-cli-logging-http1` vs CLI | **35,112**<br><sub>(93 MiB / 38.7% CPU · 44.0 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-lb-leasttime-http1` vs route | **28,962**<br><sub>(134 MiB / 67.8% CPU · 93.7 µs CPU/req)</sub> | **0.81×** | ≥ **0.50×** |
| `twp-cli-dialect-twp-http1` vs CLI † | **50,228**<br><sub>(83 MiB / 36.4% CPU · 29.0 µs CPU/req)</sub> | **1.25×** | ≥ **0.50×** |
| `twp-cli-script-lua-noop-http1` vs route † | **42,676**<br><sub>(121 MiB / 47.5% CPU · 44.5 µs CPU/req)</sub> | **0.77×** | ≥ **0.50×** |
| `twp-cli-script-lua-header-http1` vs route | **21,105**<br><sub>(121 MiB / 57.0% CPU · 108.0 µs CPU/req)</sub> | **0.58×** | ≥ **0.50×** |
| `twp-cli-script-wasm-noop-http1` vs route | **38,281**<br><sub>(129 MiB / 47.9% CPU · 50.0 µs CPU/req)</sub> | **0.79×** | ≥ **0.50×** |
| `twp-cli-script-lua-slow-upstream-http1` vs slow upstream † | **3,085**<br><sub>(197 MiB / 14.0% CPU · 181.1 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-script-1in50-http1` vs route † | **43,939**<br><sub>(179 MiB / 46.0% CPU · 41.8 µs CPU/req)</sub> | **0.80×** | ≥ **0.50×** |
| `twp-cli-plugin-dotnet-noop-http1` vs route | **39,386**<br><sub>(120 MiB / 46.5% CPU · 47.2 µs CPU/req)</sub> | **0.81×** | ≥ **0.50×** |
| `twp-cli-geo-http1` vs route † | **55,354**<br><sub>(91 MiB / 39.6% CPU · 28.6 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-compress-h2-h2` vs route † | **50,177**<br><sub>(91 MiB / 39.3% CPU · 31.3 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-compress-h3` vs route † | **36,334**<br><sub>(91 MiB / 40.6% CPU · 44.7 µs CPU/req)</sub> | **1.13×** | ≥ **0.50×** |
| `twp-cli-health-grpc-http1` vs route † | **70,113**<br><sub>(91 MiB / 39.5% CPU · 22.6 µs CPU/req)</sub> | **1.02×** | ≥ **0.50×** |
| `twp-cli-zoneaware-http1` vs route † | **55,721**<br><sub>(90 MiB / 39.1% CPU · 28.1 µs CPU/req)</sub> | **1.01×** | ≥ **0.50×** |
| `twp-cli-tcp-tlsterm` vs route † | **51,083**<br><sub>(92 MiB / 39.9% CPU · 31.2 µs CPU/req)</sub> | **1.07×** | ≥ **0.50×** |
| `twp-ws-h3` vs route † | **53,921**<br><sub>(91 MiB / 40.7% CPU · 30.2 µs CPU/req)</sub> | **0.98×** | ≥ **0.50×** |
| `twp-cli-compress-zstd-http1` vs route † | **50,493**<br><sub>(91 MiB / 40.1% CPU · 31.7 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-overload-http1` vs route † | **35,807**<br><sub>(91 MiB / 41.2% CPU · 46.0 µs CPU/req)</sub> | **1.12×** | ≥ **0.50×** |
| `twp-cli-hotrestart-http1` vs route † | **68,880**<br><sub>(91 MiB / 39.6% CPU · 23.0 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |

`validate-edition-gates.ps1` floors are **0.50×**. Each ÷ column uses the two arms from the same job. Circuit breaker and idempotent retry stay on the session path, so a ratio near intercept is expected. Local smoke ratios are pre-CI validation only and are not published.

## Heavier reverse workloads

Same runners and harness as the tiny-GET tables, but with larger bodies, POST, lossy links, TLS cost, and architecture-sensitive paths (slow consumer / early response / duplex). **PUT with the same body is the same proxy work as POST; DELETE with no body matches GET** — only POST is published. Bodies/POST/lossy stay **half-duplex**. Local cool-paired numbers are for pre-CI validation and are not published. How maintainers refresh these tables (modes, shards, paste scripts) is under [Maintainer notes](#user-content-maintainer-notes). **Larger-body check:** 64 / 256 KiB H2 TLS→H2 TLS is where body copy dominates headers — ratios vs YARP are in the tables below (@ `edac0f82f`), unlike the tiny-GET H2↔H2 medals above. Those cells also show goodput (MiB/s) and µs CPU/req, and the medal on those rows follows goodput.

Lossy link = **userspace** delay/drop shim (not kernel `netem`): TCP gets per-buffer delay + occasional whole-connection stalls (honest head-of-line for multiplexed HTTP/2); UDP is **loss% only** (no per-datagram delay) + drops (QUIC / MsQuic-safe). Lossy tables publish HTTP/1, HTTP/2, and HTTP/3.

### Windows — heavier reverse GET (64 KiB / 256 KiB)

Median of **3** repeats on `windows-latest` @ `edac0f82f`. Source: Actions [49080350877](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080350877) (`compare-bodies`). Warmup 2s / measure 8s. **RPS cells** include `(MiB / CPU%)` footprints. Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).



























| Body | Client | Origin | TWP | nginx | YARP |
|---|---|---|---:|---:|---:|
| 64 KiB † | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **6,032**<br><sub>(85 MiB / 24.5% CPU · 377 MiB/s · 162.2 µs CPU/req)</sub> | **882**<br><sub>(145 MiB / 24.6% CPU · 55 MiB/s · 1116.8 µs CPU/req)</sub> | **4,269**<br><sub>(140 MiB / 39.0% CPU · 267 MiB/s · 365.5 µs CPU/req)</sub> |
| 64 KiB † | HTTP/2 · TLS | HTTP/1 · plain | **5,737**<br><sub>(168 MiB / 33.6% CPU · 359 MiB/s · 234.6 µs CPU/req)</sub> | **952**<br><sub>(145 MiB / 24.9% CPU · 59 MiB/s · 1046.4 µs CPU/req)</sub> | 🥇 **6,326**<br><sub>(140 MiB / 52.3% CPU · 395 MiB/s · 330.8 µs CPU/req)</sub> |
| 64 KiB † | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **3,604**<br><sub>(132 MiB / 37.5% CPU · 225 MiB/s · 415.8 µs CPU/req)</sub> | *Not possible (no QUIC)* | **3,486**<br><sub>(193 MiB / 55.0% CPU · 218 MiB/s · 631.0 µs CPU/req)</sub> |
| 256 KiB | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **2,080**<br><sub>(137 MiB / 29.0% CPU · 520 MiB/s · 557.6 µs CPU/req)</sub> | **175**<br><sub>(146 MiB / 24.6% CPU · 44 MiB/s · 5628.8 µs CPU/req)</sub> | **1,949**<br><sub>(135 MiB / 32.1% CPU · 487 MiB/s · 659.2 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/1 · plain | **2,911**<br><sub>(179 MiB / 46.5% CPU · 728 MiB/s · 638.8 µs CPU/req)</sub> | **211**<br><sub>(145 MiB / 24.6% CPU · 53 MiB/s · 4673.9 µs CPU/req)</sub> | 🥇 **3,091**<br><sub>(134 MiB / 45.8% CPU · 773 MiB/s · 592.7 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **681**<br><sub>(248 MiB / 54.5% CPU · 170 MiB/s · 3199.8 µs CPU/req)</sub> | *Not possible (no QUIC)* | **368**<br><sub>(178 MiB / 56.4% CPU · 92 MiB/s · 6128.1 µs CPU/req)</sub> |
| 64 KiB † | HTTP/2 · plain | HTTP/1 · plain | **11,467**<br><sub>(150 MiB / 26.6% CPU · 717 MiB/s · 92.9 µs CPU/req)</sub> | **6,407**<br><sub>(130 MiB / 24.5% CPU · 400 MiB/s · 152.8 µs CPU/req)</sub> | 🥇 **13,086**<br><sub>(130 MiB / 51.7% CPU · 818 MiB/s · 158.0 µs CPU/req)</sub> |
| 64 KiB † | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **3,890**<br><sub>(182 MiB / 32.1% CPU · 243 MiB/s · 330.6 µs CPU/req)</sub> | *Not possible* | **3,066**<br><sub>(143 MiB / 45.1% CPU · 192 MiB/s · 588.4 µs CPU/req)</sub> |
| 64 KiB † | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **2,956**<br><sub>(177 MiB / 29.9% CPU · 185 MiB/s · 403.9 µs CPU/req)</sub> | *Not possible* | **2,492**<br><sub>(147 MiB / 42.4% CPU · 156 MiB/s · 680.8 µs CPU/req)</sub> |
| 64 KiB † | HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **2,571**<br><sub>(155 MiB / 55.4% CPU · 161 MiB/s · 861.3 µs CPU/req)</sub> | *Not possible* | **1,834**<br><sub>(202 MiB / 56.9% CPU · 115 MiB/s · 1240.6 µs CPU/req)</sub> |
| 64 KiB † | HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **3,112**<br><sub>(174 MiB / 51.9% CPU · 195 MiB/s · 667.1 µs CPU/req)</sub> | *Not possible (no QUIC)* | **1,765**<br><sub>(211 MiB / 57.0% CPU · 110 MiB/s · 1291.8 µs CPU/req)</sub> |
| 256 KiB † | HTTP/2 · plain | HTTP/1 · plain | 🥇 **5,409**<br><sub>(170 MiB / 36.0% CPU · 1,352 MiB/s · 266.2 µs CPU/req)</sub> | **1,594**<br><sub>(131 MiB / 23.1% CPU · 399 MiB/s · 580.1 µs CPU/req)</sub> | **4,727**<br><sub>(131 MiB / 42.4% CPU · 1,182 MiB/s · 359.2 µs CPU/req)</sub> |
| 256 KiB † | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **3,125**<br><sub>(256 MiB / 42.6% CPU · 781 MiB/s · 544.7 µs CPU/req)</sub> | *Not possible* | **2,520**<br><sub>(156 MiB / 50.5% CPU · 630 MiB/s · 801.1 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **2,002**<br><sub>(237 MiB / 40.1% CPU · 500 MiB/s · 801.0 µs CPU/req)</sub> | *Not possible* | **1,876**<br><sub>(153 MiB / 41.2% CPU · 469 MiB/s · 879.6 µs CPU/req)</sub> |
| 256 KiB † | HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **458**<br><sub>(180 MiB / 50.5% CPU · 115 MiB/s · 4412.0 µs CPU/req)</sub> | *Not possible* | **0**<br><sub>(peak 272 · 164 MiB / 51.6% CPU)</sub> |
| 256 KiB † | HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **457**<br><sub>(260 MiB / 52.7% CPU · 114 MiB/s · 4611.1 µs CPU/req)</sub> | *Not possible (no QUIC)* | **0**<br><sub>(peak 231 · 165 MiB / 51.1% CPU)</sub> |

nginx/Windows collapses on large reverse bodies in this harness; treat as same-OS only. Prefer the ratio columns; absolute RPS swings by VM.

### Linux — heavier reverse GET (64 KiB / 256 KiB)

Median of **3** repeats @ `edac0f82f`. Source: Actions [49080350877](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080350877) (`compare-bodies`). Warmup 2s / measure 8s. Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.


| Body | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| 64 KiB † | HTTP/1 · TLS | HTTP/1 · plain | **7,978**<br><sub>(80 MiB / 25.0% CPU · 499 MiB/s · 125.2 µs CPU/req)</sub> | **8,591**<br><sub>(41 MiB / 50.2% CPU · 537 MiB/s · 233.8 µs CPU/req)</sub> | 🥇 **11,620**<br><sub>(52 MiB / 36.6% CPU · 726 MiB/s · 126.2 µs CPU/req)</sub> | **9,571**<br><sub>(91 MiB / 40.2% CPU · 598 MiB/s · 167.9 µs CPU/req)</sub> | **7,350**<br><sub>(117 MiB / 55.8% CPU · 459 MiB/s · 303.5 µs CPU/req)</sub> |
| 64 KiB † | HTTP/2 · TLS | HTTP/1 · plain | **8,026**<br><sub>(140 MiB / 31.7% CPU · 502 MiB/s · 157.8 µs CPU/req)</sub> | **11,212**<br><sub>(40 MiB / 42.1% CPU · 701 MiB/s · 150.2 µs CPU/req)</sub> | **10,907**<br><sub>(53 MiB / 34.3% CPU · 682 MiB/s · 125.8 µs CPU/req)</sub> | 🥇 **11,792**<br><sub>(92 MiB / 39.8% CPU · 737 MiB/s · 134.9 µs CPU/req)</sub> | **7,767**<br><sub>(117 MiB / 57.4% CPU · 485 MiB/s · 295.5 µs CPU/req)</sub> |
| 64 KiB † | HTTP/3 · QUIC | HTTP/1 · plain | **2,575**<br><sub>(104 MiB / 33.5% CPU · 161 MiB/s · 519.7 µs CPU/req)</sub> | **2,639**<br><sub>(53 MiB / 37.1% CPU · 165 MiB/s · 562.8 µs CPU/req)</sub> | 🥇 **3,918**<br><sub>(58 MiB / 29.1% CPU · 245 MiB/s · 297.4 µs CPU/req)</sub> | **3,777**<br><sub>(97 MiB / 50.8% CPU · 236 MiB/s · 537.5 µs CPU/req)</sub> | **2,228**<br><sub>(190 MiB / 56.4% CPU · 139 MiB/s · 1011.5 µs CPU/req)</sub> |
| 256 KiB | HTTP/1 · TLS | HTTP/1 · plain | **5,052**<br><sub>(82 MiB / 33.5% CPU · 1,263 MiB/s · 265.6 µs CPU/req)</sub> | **4,141**<br><sub>(41 MiB / 40.6% CPU · 1,035 MiB/s · 392.7 µs CPU/req)</sub> | 🥇 **5,836**<br><sub>(51 MiB / 25.1% CPU · 1,459 MiB/s · 172.0 µs CPU/req)</sub> | **5,123**<br><sub>(104 MiB / 31.4% CPU · 1,281 MiB/s · 245.0 µs CPU/req)</sub> | **4,369**<br><sub>(122 MiB / 41.4% CPU · 1,092 MiB/s · 379.4 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/1 · plain | **2,169**<br><sub>(163 MiB / 38.3% CPU · 542 MiB/s · 707.0 µs CPU/req)</sub> | **1,512**<br><sub>(41 MiB / 53.2% CPU · 378 MiB/s · 1408.3 µs CPU/req)</sub> | **2,219**<br><sub>(51 MiB / 43.5% CPU · 555 MiB/s · 784.4 µs CPU/req)</sub> | 🥇 **2,578**<br><sub>(108 MiB / 37.9% CPU · 645 MiB/s · 588.6 µs CPU/req)</sub> | **2,048**<br><sub>(122 MiB / 46.7% CPU · 512 MiB/s · 912.5 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **1,717**<br><sub>(172 MiB / 40.3% CPU · 429 MiB/s · 938.8 µs CPU/req)</sub> | **993**<br><sub>(53 MiB / 29.1% CPU · 248 MiB/s · 1173.9 µs CPU/req)</sub> | 🥇 **2,502**<br><sub>(60 MiB / 33.9% CPU · 625 MiB/s · 542.5 µs CPU/req)</sub> | **2,158**<br><sub>(112 MiB / 46.7% CPU · 540 MiB/s · 865.4 µs CPU/req)</sub> | **1,589**<br><sub>(180 MiB / 51.9% CPU · 397 MiB/s · 1306.0 µs CPU/req)</sub> |
| 64 KiB † | HTTP/2 · plain | HTTP/1 · plain | **9,179**<br><sub>(131 MiB / 29.5% CPU · 574 MiB/s · 128.4 µs CPU/req)</sub> | 🥇 **11,583**<br><sub>(34 MiB / 43.7% CPU · 724 MiB/s · 150.8 µs CPU/req)</sub> | **10,190**<br><sub>(43 MiB / 28.6% CPU · 637 MiB/s · 112.4 µs CPU/req)</sub> | **11,449**<br><sub>(86 MiB / 39.6% CPU · 716 MiB/s · 138.4 µs CPU/req)</sub> | **8,591**<br><sub>(109 MiB / 55.9% CPU · 537 MiB/s · 260.3 µs CPU/req)</sub> |
| 64 KiB † | HTTP/2 · TLS | HTTP/2 · plain | **4,604**<br><sub>(148 MiB / 29.1% CPU · 288 MiB/s · 252.8 µs CPU/req)</sub> | *Not possible* | **4,716**<br><sub>(56 MiB / 33.3% CPU · 295 MiB/s · 282.7 µs CPU/req)</sub> | 🥇 **6,979**<br><sub>(94 MiB / 41.1% CPU · 436 MiB/s · 235.4 µs CPU/req)</sub> | **4,164**<br><sub>(146 MiB / 57.6% CPU · 260 MiB/s · 553.3 µs CPU/req)</sub> |
| 64 KiB † | HTTP/2 · TLS | HTTP/2 · TLS | **6,239**<br><sub>(142 MiB / 27.7% CPU · 390 MiB/s · 177.5 µs CPU/req)</sub> | *Not possible* | **8,540**<br><sub>(58 MiB / 32.0% CPU · 534 MiB/s · 149.7 µs CPU/req)</sub> | 🥇 **8,904**<br><sub>(99 MiB / 38.3% CPU · 557 MiB/s · 172.1 µs CPU/req)</sub> | **5,836**<br><sub>(139 MiB / 49.3% CPU · 365 MiB/s · 337.7 µs CPU/req)</sub> |
| 64 KiB † | HTTP/3 · QUIC | HTTP/2 · TLS | **3,789**<br><sub>(141 MiB / 45.3% CPU · 237 MiB/s · 478.1 µs CPU/req)</sub> | *Not possible* | 🥇 **5,322**<br><sub>(63 MiB / 37.9% CPU · 333 MiB/s · 285.2 µs CPU/req)</sub> | **3,784**<br><sub>(104 MiB / 46.4% CPU · 236 MiB/s · 490.0 µs CPU/req)</sub> | **2,772**<br><sub>(206 MiB / 53.8% CPU · 173 MiB/s · 776.9 µs CPU/req)</sub> |
| 64 KiB † | HTTP/3 · QUIC | HTTP/1 · TLS | **4,724**<br><sub>(116 MiB / 41.7% CPU · 295 MiB/s · 352.8 µs CPU/req)</sub> | **2,856**<br><sub>(57 MiB / 23.8% CPU · 178 MiB/s · 333.1 µs CPU/req)</sub> | 🥇 **6,748**<br><sub>(59 MiB / 34.2% CPU · 422 MiB/s · 202.7 µs CPU/req)</sub> | **5,310**<br><sub>(98 MiB / 43.5% CPU · 332 MiB/s · 327.8 µs CPU/req)</sub> | **3,268**<br><sub>(219 MiB / 56.0% CPU · 204 MiB/s · 684.8 µs CPU/req)</sub> |
| 256 KiB † | HTTP/2 · plain | HTTP/1 · plain | **3,047**<br><sub>(154 MiB / 34.4% CPU · 762 MiB/s · 451.8 µs CPU/req)</sub> | **1,955**<br><sub>(34 MiB / 48.6% CPU · 489 MiB/s · 994.3 µs CPU/req)</sub> | **3,231**<br><sub>(42 MiB / 31.3% CPU · 808 MiB/s · 387.0 µs CPU/req)</sub> | 🥇 **3,430**<br><sub>(105 MiB / 33.1% CPU · 857 MiB/s · 386.4 µs CPU/req)</sub> | **2,457**<br><sub>(113 MiB / 50.7% CPU · 614 MiB/s · 825.8 µs CPU/req)</sub> |
| 256 KiB † | HTTP/2 · TLS | HTTP/2 · plain | **2,188**<br><sub>(175 MiB / 38.3% CPU · 547 MiB/s · 700.2 µs CPU/req)</sub> | *Not possible* | **2,468**<br><sub>(64 MiB / 31.4% CPU · 617 MiB/s · 508.5 µs CPU/req)</sub> | 🥇 **2,624**<br><sub>(104 MiB / 32.2% CPU · 656 MiB/s · 491.2 µs CPU/req)</sub> | **1,520**<br><sub>(159 MiB / 54.3% CPU · 380 MiB/s · 1427.9 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · TLS | **1,495**<br><sub>(238 MiB / 40.0% CPU · 374 MiB/s · 1069.4 µs CPU/req)</sub> | *Not possible* | **1,394**<br><sub>(62 MiB / 42.5% CPU · 349 MiB/s · 1220.2 µs CPU/req)</sub> | 🥇 **1,496**<br><sub>(103 MiB / 39.0% CPU · 374 MiB/s · 1043.9 µs CPU/req)</sub> | **1,113**<br><sub>(137 MiB / 41.7% CPU · 278 MiB/s · 1500.2 µs CPU/req)</sub> |
| 256 KiB † | HTTP/3 · QUIC | HTTP/2 · TLS | **696**<br><sub>(183 MiB / 46.5% CPU · 174 MiB/s · 2669.2 µs CPU/req)</sub> | *Not possible* | 🥇 **1,035**<br><sub>(69 MiB / 35.1% CPU · 259 MiB/s · 1357.3 µs CPU/req)</sub> | **846**<br><sub>(111 MiB / 38.2% CPU · 212 MiB/s · 1808.0 µs CPU/req)</sub> | **584**<br><sub>(207 MiB / 50.6% CPU · 146 MiB/s · 3467.8 µs CPU/req)</sub> |
| 256 KiB † | HTTP/3 · QUIC | HTTP/1 · TLS | **1,484**<br><sub>(207 MiB / 42.8% CPU · 371 MiB/s · 1152.5 µs CPU/req)</sub> | **1,007**<br><sub>(58 MiB / 23.5% CPU · 252 MiB/s · 933.2 µs CPU/req)</sub> | 🥇 **2,411**<br><sub>(62 MiB / 32.6% CPU · 603 MiB/s · 541.0 µs CPU/req)</sub> | **2,056**<br><sub>(111 MiB / 41.2% CPU · 514 MiB/s · 801.1 µs CPU/req)</sub> | **1,290**<br><sub>(225 MiB / 55.0% CPU · 323 MiB/s · 1706.3 µs CPU/req)</sub> |

Prefer the ratio columns; absolute RPS swings by VM.

### macOS — heavier reverse GET (64 KiB / 256 KiB)

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `edac0f82f`. Source: Actions [49080350877](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080350877) (`compare-bodies`). Warmup 2s / measure 8s. Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.

| Body | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| 64 KiB | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB † | HTTP/3 · QUIC | HTTP/1 · plain | **1,487**<br><sub>(146 MiB / 29.7% CPU · 93 MiB/s · 600.0 µs CPU/req)</sub> | **2,220**<br><sub>(100 MiB / 25.7% CPU · 139 MiB/s · 347.8 µs CPU/req)</sub> | 🥇 **2,226**<br><sub>(121 MiB / 27.5% CPU · 139 MiB/s · 370.8 µs CPU/req)</sub> | **1,906**<br><sub>(132 MiB / 44.3% CPU · 119 MiB/s · 696.8 µs CPU/req)</sub> | **1,348**<br><sub>(238 MiB / 41.4% CPU · 84 MiB/s · 921.5 µs CPU/req)</sub> |
| 256 KiB | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **158**<br><sub>(peak 204 · 151 MiB / 25.7% CPU · 40 MiB/s · 4868.6 µs CPU/req)</sub> | 🥇 **656**<br><sub>(98 MiB / 24.3% CPU · 164 MiB/s · 1110.9 µs CPU/req)</sub> | **412**<br><sub>(peak 527 · 109 MiB / 25.3% CPU · 103 MiB/s · 1842.0 µs CPU/req)</sub> | **548**<br><sub>(150 MiB / 46.5% CPU · 137 MiB/s · 2546.0 µs CPU/req)</sub> | **380**<br><sub>(212 MiB / 30.4% CPU · 95 MiB/s · 2400.8 µs CPU/req)</sub> |
| 64 KiB † | HTTP/2 · plain | HTTP/1 · plain | **3,579**<br><sub>(236 MiB / 22.7% CPU · 224 MiB/s · 190.3 µs CPU/req)</sub> | 🥇 **6,792**<br><sub>(74 MiB / 14.6% CPU · 425 MiB/s · 64.3 µs CPU/req)</sub> | **6,030**<br><sub>(106 MiB / 22.2% CPU · 377 MiB/s · 110.3 µs CPU/req)</sub> | **4,880**<br><sub>(136 MiB / 20.2% CPU · 305 MiB/s · 124.2 µs CPU/req)</sub> | **3,752**<br><sub>(170 MiB / 37.8% CPU · 234 MiB/s · 302.1 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB † | HTTP/2 · plain | HTTP/1 · plain | **1,879**<br><sub>(246 MiB / 29.0% CPU · 470 MiB/s · 463.6 µs CPU/req)</sub> | **2,094**<br><sub>(74 MiB / 18.0% CPU · 524 MiB/s · 257.9 µs CPU/req)</sub> | **2,409**<br><sub>(103 MiB / 19.8% CPU · 602 MiB/s · 246.6 µs CPU/req)</sub> | 🥇 **3,064**<br><sub>(153 MiB / 23.2% CPU · 766 MiB/s · 226.9 µs CPU/req)</sub> | **2,007**<br><sub>(173 MiB / 38.1% CPU · 502 MiB/s · 569.9 µs CPU/req)</sub> |
| 256 KiB † | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **579**<br><sub>(229 MiB / 22.6% CPU · 145 MiB/s · 1172.9 µs CPU/req)</sub> | *Not possible* | **560**<br><sub>(131 MiB / 16.8% CPU · 140 MiB/s · 897.8 µs CPU/req)</sub> | **578**<br><sub>(131 MiB / 18.1% CPU · 144 MiB/s · 937.2 µs CPU/req)</sub> | **162**<br><sub>(149 MiB / 29.4% CPU · 40 MiB/s · 5465.0 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

### Windows — POST 64 KiB request + 64 KiB response

Median of **3** repeats on `windows-latest` @ `edac0f82f`. Source: Actions [49080361025](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080361025) (`compare-post`). Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).



























| Client | Origin | TWP | nginx | YARP |
|---|---|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | 🥇 **5,644**<br><sub>(124 MiB / 42.8% CPU · 706 MiB/s · 303.1 µs CPU/req)</sub> | **381**<br><sub>(144 MiB / 24.8% CPU · 48 MiB/s · 2604.0 µs CPU/req)</sub> | **3,869**<br><sub>(134 MiB / 52.9% CPU · 484 MiB/s · 546.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | 🥇 **5,738**<br><sub>(192 MiB / 41.8% CPU · 717 MiB/s · 291.2 µs CPU/req)</sub> | **486**<br><sub>(150 MiB / 24.9% CPU · 61 MiB/s · 2045.7 µs CPU/req)</sub> | **5,178**<br><sub>(133 MiB / 48.4% CPU · 647 MiB/s · 374.0 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | **2,754**<br><sub>(177 MiB / 51.7% CPU · 344 MiB/s · 751.0 µs CPU/req)</sub> | *Not possible (no QUIC)* | 🥇 **3,238**<br><sub>(228 MiB / 53.2% CPU · 405 MiB/s · 657.1 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/1 · plain | 🥇 **3,338**<br><sub>(162 MiB / 28.0% CPU · 417 MiB/s · 336.0 µs CPU/req)</sub> | **2,035**<br><sub>(135 MiB / 23.9% CPU · 254 MiB/s · 469.4 µs CPU/req)</sub> | **2,344**<br><sub>(110 MiB / 43.9% CPU · 293 MiB/s · 749.5 µs CPU/req)</sub> |
| HTTP/2 · TLS † | HTTP/2 · plain | **4,192**<br><sub>(169 MiB / 25.5% CPU · 524 MiB/s · 243.2 µs CPU/req)</sub> | *Not possible* | 🥇 **4,559**<br><sub>(159 MiB / 52.0% CPU · 570 MiB/s · 455.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **3,163**<br><sub>(170 MiB / 40.3% CPU · 395 MiB/s · 509.9 µs CPU/req)</sub> | *Not possible* | **2,484**<br><sub>(147 MiB / 49.2% CPU · 310 MiB/s · 792.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/2 · TLS | **903**<br><sub>(191 MiB / 40.2% CPU · 113 MiB/s · 1783.3 µs CPU/req)</sub> | *Not possible* | 🥇 **959**<br><sub>(211 MiB / 44.3% CPU · 120 MiB/s · 1846.3 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/1 · TLS | **832**<br><sub>(182 MiB / 39.3% CPU · 104 MiB/s · 1890.2 µs CPU/req)</sub> | *Not possible (no QUIC)* | 🥇 **1,036**<br><sub>(206 MiB / 45.4% CPU · 130 MiB/s · 1752.8 µs CPU/req)</sub> |

TWP leads H2→H1 POST (about **1.1–1.3×** YARP) and H3 POST (about **1.0–1.1×** YARP). H2 TLS→H2 TLS POST sustain is about **1.2–1.4×** YARP.

### Linux — POST 64 KiB request + 64 KiB response

Median of **3** repeats @ `edac0f82f`. Source: Actions [49080361025](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080361025) (`compare-post`). Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.


| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | **7,731**<br><sub>(104 MiB / 42.4% CPU · 966 MiB/s · 219.5 µs CPU/req)</sub> | **5,835**<br><sub>(41 MiB / 49.9% CPU · 729 MiB/s · 341.9 µs CPU/req)</sub> | 🥇 **8,296**<br><sub>(55 MiB / 40.5% CPU · 1,037 MiB/s · 195.3 µs CPU/req)</sub> | **7,772**<br><sub>(91 MiB / 44.0% CPU · 972 MiB/s · 226.3 µs CPU/req)</sub> | **4,923**<br><sub>(133 MiB / 54.8% CPU · 615 MiB/s · 444.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | **8,148**<br><sub>(178 MiB / 43.2% CPU · 1,018 MiB/s · 211.9 µs CPU/req)</sub> | **8,548**<br><sub>(46 MiB / 41.0% CPU · 1,068 MiB/s · 192.0 µs CPU/req)</sub> | 🥇 **8,980**<br><sub>(55 MiB / 42.1% CPU · 1,123 MiB/s · 187.7 µs CPU/req)</sub> | **6,159**<br><sub>(peak 9,024 · 85 MiB / 38.1% CPU · 770 MiB/s · 247.6 µs CPU/req)</sub> | **6,899**<br><sub>(129 MiB / 50.1% CPU · 862 MiB/s · 290.6 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | **2,377**<br><sub>(150 MiB / 43.4% CPU · 297 MiB/s · 730.5 µs CPU/req)</sub> | **1,034**<br><sub>(51 MiB / 51.0% CPU · 129 MiB/s · 1974.7 µs CPU/req)</sub> | 🥇 **2,626**<br><sub>(58 MiB / 43.0% CPU · 328 MiB/s · 655.3 µs CPU/req)</sub> | **0**<br><sub>(89 MiB / 0.2% CPU)</sub> | **2,287**<br><sub>(191 MiB / 50.4% CPU · 286 MiB/s · 882.2 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/1 · plain | **5,201**<br><sub>(169 MiB / 29.5% CPU · 650 MiB/s · 227.1 µs CPU/req)</sub> | **6,305**<br><sub>(40 MiB / 43.4% CPU · 788 MiB/s · 275.3 µs CPU/req)</sub> | 🥇 **6,391**<br><sub>(46 MiB / 29.0% CPU · 799 MiB/s · 181.8 µs CPU/req)</sub> | **0**<br><sub>(peak 6,603 · 87 MiB / 37.4% CPU)</sub> | **4,882**<br><sub>(118 MiB / 55.7% CPU · 610 MiB/s · 456.3 µs CPU/req)</sub> |
| HTTP/2 · TLS † | HTTP/2 · plain | **4,516**<br><sub>(155 MiB / 27.0% CPU · 564 MiB/s · 239.2 µs CPU/req)</sub> | *Not possible* | **5,480**<br><sub>(58 MiB / 32.9% CPU · 685 MiB/s · 240.0 µs CPU/req)</sub> | 🥇 **6,773**<br><sub>(96 MiB / 33.7% CPU · 847 MiB/s · 199.2 µs CPU/req)</sub> | **3,559**<br><sub>(150 MiB / 50.7% CPU · 445 MiB/s · 569.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **6,659**<br><sub>(170 MiB / 41.2% CPU · 832 MiB/s · 247.2 µs CPU/req)</sub> | *Not possible* | **5,698**<br><sub>(56 MiB / 44.0% CPU · 712 MiB/s · 308.9 µs CPU/req)</sub> | **6,625**<br><sub>(99 MiB / 41.8% CPU · 828 MiB/s · 252.6 µs CPU/req)</sub> | **4,571**<br><sub>(136 MiB / 40.6% CPU · 571 MiB/s · 355.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/2 · TLS | **1,596**<br><sub>(172 MiB / 36.7% CPU · 199 MiB/s · 920.4 µs CPU/req)</sub> | *Not possible* | 🥇 **3,057**<br><sub>(62 MiB / 30.2% CPU · 382 MiB/s · 394.6 µs CPU/req)</sub> | **0**<br><sub>(88 MiB / 0.1% CPU)</sub> | **1,945**<br><sub>(202 MiB / 53.5% CPU · 243 MiB/s · 1100.5 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/1 · TLS | **858**<br><sub>(145 MiB / 37.5% CPU · 107 MiB/s · 1745.6 µs CPU/req)</sub> | **726**<br><sub>(54 MiB / 44.8% CPU · 91 MiB/s · 2467.8 µs CPU/req)</sub> | 🥇 **1,378**<br><sub>(61 MiB / 30.1% CPU · 172 MiB/s · 873.3 µs CPU/req)</sub> | **0**<br><sub>(90 MiB / 0.3% CPU)</sub> | **1,137**<br><sub>(202 MiB / 53.2% CPU · 142 MiB/s · 1872.8 µs CPU/req)</sub> |

Linux nginx H1/H2/H3 POST completed (nginx.org mainline). TWP÷YARP H1 ≈ **1.5×**; H2→H1 ≈ **1.2×**; H3 ≈ **1.1×**. TWP÷nginx H3 ≈ **6×**.

### macOS — POST 64 KiB request + 64 KiB response

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `edac0f82f`. Source: Actions [49080361025](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080361025) (`compare-post`). Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · plain | **1,109**<br><sub>(181 MiB / 28.9% CPU · 139 MiB/s · 782.3 µs CPU/req)</sub> | 🥇 **1,425**<br><sub>(98 MiB / 24.4% CPU · 178 MiB/s · 514.5 µs CPU/req)</sub> | **1,124**<br><sub>(peak 1,235 · 122 MiB / 27.8% CPU · 141 MiB/s · 742.2 µs CPU/req)</sub> | **1,087**<br><sub>(138 MiB / 44.5% CPU · 136 MiB/s · 1229.5 µs CPU/req)</sub> | **983**<br><sub>(248 MiB / 34.6% CPU · 123 MiB/s · 1056.3 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/1 · plain | **2,362**<br><sub>(241 MiB / 23.1% CPU · 295 MiB/s · 293.7 µs CPU/req)</sub> | 🥇 **3,953**<br><sub>(87 MiB / 15.2% CPU · 494 MiB/s · 115.5 µs CPU/req)</sub> | **3,195**<br><sub>(112 MiB / 19.2% CPU · 399 MiB/s · 180.1 µs CPU/req)</sub> | **2,148**<br><sub>(135 MiB / 16.3% CPU · 268 MiB/s · 228.0 µs CPU/req)</sub> | **1,980**<br><sub>(158 MiB / 42.3% CPU · 248 MiB/s · 640.6 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

### Windows — lossy / high-RTT (H2 HOL / H3 loss)

Userspace **5 ms** one-way delay + **1%** TCP connection stall (H1/H2); UDP is **loss% only** (no per-datagram delay; MsQuic-safe) + **1%** datagram drop (H3); **64 KiB** GET. Median of **3** repeats on `windows-latest` @ `edac0f82f` — [49082727481](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082727481) (`compare-lossy`). Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).


| Client | Origin | TWP | nginx | YARP |
|---|---|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | **671**<br><sub>(91 MiB / 5.2% CPU · 42 MiB/s · 309.4 µs CPU/req)</sub> | **663**<br><sub>(145 MiB / 5.0% CPU · 41 MiB/s · 299.8 µs CPU/req)</sub> | 🥇 **678**<br><sub>(133 MiB / 4.8% CPU · 42 MiB/s · 281.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | **216**<br><sub>(122 MiB / 2.4% CPU · 14 MiB/s · 434.8 µs CPU/req)</sub> | 🥇 **245**<br><sub>(146 MiB / 6.5% CPU · 15 MiB/s · 1066.4 µs CPU/req)</sub> | **235**<br><sub>(114 MiB / 2.8% CPU · 15 MiB/s · 476.4 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/1 · plain | 🥇 **874**<br><sub>(132 MiB / 27.4% CPU · 55 MiB/s · 1254.6 µs CPU/req)</sub> | *Not possible (no QUIC)* | **548**<br><sub>(185 MiB / 26.8% CPU · 34 MiB/s · 1954.0 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/1 · plain | **222**<br><sub>(113 MiB / 5.4% CPU · 14 MiB/s · 974.4 µs CPU/req)</sub> | 🥇 **250**<br><sub>(130 MiB / 1.7% CPU · 16 MiB/s · 277.2 µs CPU/req)</sub> | **245**<br><sub>(104 MiB / 8.5% CPU · 15 MiB/s · 1388.8 µs CPU/req)</sub> |
| HTTP/2 · TLS † | HTTP/2 · plain | **217**<br><sub>(117 MiB / 4.4% CPU · 14 MiB/s · 816.6 µs CPU/req)</sub> | *Not possible* | 🥇 **234**<br><sub>(117 MiB / 10.6% CPU · 15 MiB/s · 1813.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | **225**<br><sub>(135 MiB / 4.3% CPU · 14 MiB/s · 774.4 µs CPU/req)</sub> | *Not possible* | 🥇 **232**<br><sub>(115 MiB / 5.0% CPU · 14 MiB/s · 858.0 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/2 · TLS | 🥇 **831**<br><sub>(150 MiB / 28.2% CPU · 52 MiB/s · 1357.9 µs CPU/req)</sub> | *Not possible* | **611**<br><sub>(179 MiB / 36.5% CPU · 38 MiB/s · 2391.6 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/1 · TLS | 🥇 **833**<br><sub>(148 MiB / 29.5% CPU · 52 MiB/s · 1415.9 µs CPU/req)</sub> | *Not possible (no QUIC)* | **552**<br><sub>(170 MiB / 33.3% CPU · 34 MiB/s · 2414.6 µs CPU/req)</sub> |

H1, H2, and H3 loss sustain are in the table. Prefer the ratio columns.

### Linux — lossy / high-RTT (H2 HOL / H3 loss)

Median of **3** repeats @ `edac0f82f`. Source: [49082727481](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082727481) (`compare-lossy`; lossy H3 uses `quic-http3`, UDP drop-only). Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.


| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | **1,216**<br><sub>(73 MiB / 7.6% CPU · 76 MiB/s · 249.6 µs CPU/req)</sub> | 🥇 **1,223**<br><sub>(41 MiB / 6.5% CPU · 76 MiB/s · 212.7 µs CPU/req)</sub> | **1,221**<br><sub>(50 MiB / 3.1% CPU · 76 MiB/s · 101.2 µs CPU/req)</sub> | **1,214**<br><sub>(87 MiB / 5.3% CPU · 76 MiB/s · 174.9 µs CPU/req)</sub> | **1,218**<br><sub>(103 MiB / 9.7% CPU · 76 MiB/s · 317.1 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | **508**<br><sub>(105 MiB / 5.4% CPU · 32 MiB/s · 428.5 µs CPU/req)</sub> | 🥇 **589**<br><sub>(41 MiB / 4.5% CPU · 37 MiB/s · 303.7 µs CPU/req)</sub> | **558**<br><sub>(51 MiB / 2.9% CPU · 35 MiB/s · 210.8 µs CPU/req)</sub> | **509**<br><sub>(87 MiB / 3.3% CPU · 32 MiB/s · 257.6 µs CPU/req)</sub> | **514**<br><sub>(92 MiB / 6.2% CPU · 32 MiB/s · 484.0 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/1 · plain | **1,368**<br><sub>(118 MiB / 22.6% CPU · 85 MiB/s · 659.8 µs CPU/req)</sub> | 🥇 **1,471**<br><sub>(52 MiB / 20.8% CPU · 92 MiB/s · 565.2 µs CPU/req)</sub> | **1,377**<br><sub>(60 MiB / 15.0% CPU · 86 MiB/s · 434.9 µs CPU/req)</sub> | **1,305**<br><sub>(96 MiB / 20.6% CPU · 82 MiB/s · 631.0 µs CPU/req)</sub> | **1,162**<br><sub>(175 MiB / 34.2% CPU · 73 MiB/s · 1179.5 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/1 · plain | **506**<br><sub>(90 MiB / 6.6% CPU · 32 MiB/s · 518.9 µs CPU/req)</sub> | 🥇 **597**<br><sub>(34 MiB / 3.8% CPU · 37 MiB/s · 251.1 µs CPU/req)</sub> | **539**<br><sub>(41 MiB / 2.0% CPU · 34 MiB/s · 150.0 µs CPU/req)</sub> | **510**<br><sub>(85 MiB / 2.3% CPU · 32 MiB/s · 178.8 µs CPU/req)</sub> | **518**<br><sub>(98 MiB / 9.6% CPU · 32 MiB/s · 743.5 µs CPU/req)</sub> |
| HTTP/2 · TLS † | HTTP/2 · plain | **506**<br><sub>(84 MiB / 9.4% CPU · 32 MiB/s · 742.2 µs CPU/req)</sub> | *Not possible* | 🥇 **555**<br><sub>(55 MiB / 4.8% CPU · 35 MiB/s · 344.3 µs CPU/req)</sub> | **506**<br><sub>(88 MiB / 5.5% CPU · 32 MiB/s · 432.2 µs CPU/req)</sub> | **510**<br><sub>(110 MiB / 19.6% CPU · 32 MiB/s · 1533.2 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | **506**<br><sub>(105 MiB / 4.4% CPU · 32 MiB/s · 350.2 µs CPU/req)</sub> | *Not possible* | 🥇 **597**<br><sub>(52 MiB / 2.9% CPU · 37 MiB/s · 197.0 µs CPU/req)</sub> | **513**<br><sub>(90 MiB / 2.9% CPU · 32 MiB/s · 226.9 µs CPU/req)</sub> | **513**<br><sub>(98 MiB / 6.0% CPU · 32 MiB/s · 470.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/2 · TLS | **1,820**<br><sub>(143 MiB / 26.9% CPU · 114 MiB/s · 591.4 µs CPU/req)</sub> | *Not possible* | **1,894**<br><sub>(64 MiB / 16.1% CPU · 118 MiB/s · 339.1 µs CPU/req)</sub> | 🥇 **1,912**<br><sub>(100 MiB / 24.4% CPU · 119 MiB/s · 510.8 µs CPU/req)</sub> | **1,296**<br><sub>(177 MiB / 40.5% CPU · 81 MiB/s · 1250.8 µs CPU/req)</sub> |
| HTTP/3 · QUIC † | HTTP/1 · TLS | **1,698**<br><sub>(129 MiB / 24.8% CPU · 106 MiB/s · 584.6 µs CPU/req)</sub> | 🥇 **1,942**<br><sub>(57 MiB / 17.7% CPU · 121 MiB/s · 363.9 µs CPU/req)</sub> | **1,892**<br><sub>(62 MiB / 16.5% CPU · 118 MiB/s · 348.9 µs CPU/req)</sub> | **1,828**<br><sub>(97 MiB / 22.8% CPU · 114 MiB/s · 497.7 µs CPU/req)</sub> | **1,310**<br><sub>(167 MiB / 38.7% CPU · 82 MiB/s · 1181.7 µs CPU/req)</sub> |

TWP H2 HOL ≫ YARP (~**7.8×**). H3 TWP÷YARP ≈ **1.07×**.

### macOS — lossy / high-RTT (H2 HOL / H3 loss)

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `edac0f82f`. Source: [49086164270](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086164270) (`compare-lossy`; lossy H3 uses `quic-http3`, UDP drop-only). Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC † | HTTP/1 · plain | **352**<br><sub>(140 MiB / 14.9% CPU · 22 MiB/s · 1268.9 µs CPU/req)</sub> | 🥇 **1,487**<br><sub>(97 MiB / 15.8% CPU · 93 MiB/s · 319.6 µs CPU/req)</sub> | **565**<br><sub>(119 MiB / 17.3% CPU · 35 MiB/s · 920.2 µs CPU/req)</sub> | **718**<br><sub>(132 MiB / 26.9% CPU · 45 MiB/s · 1124.0 µs CPU/req)</sub> | **670**<br><sub>(236 MiB / 35.8% CPU · 42 MiB/s · 1601.5 µs CPU/req)</sub> |
| HTTP/2 · plain † | HTTP/1 · plain | 🥇 **208**<br><sub>(143 MiB / 3.7% CPU · 13 MiB/s · 528.4 µs CPU/req)</sub> | **206**<br><sub>(74 MiB / 0.8% CPU · 13 MiB/s · 123.5 µs CPU/req)</sub> | **192**<br><sub>(101 MiB / 1.6% CPU · 12 MiB/s · 247.3 µs CPU/req)</sub> | **192**<br><sub>(128 MiB / 1.8% CPU · 12 MiB/s · 278.4 µs CPU/req)</sub> | **200**<br><sub>(143 MiB / 7.0% CPU · 12 MiB/s · 1053.5 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

### Architecture-sensitive

These runs isolate slow app readers, origin-early response, HTTP/2 duplex, and WebSocket echo. Treat them as shape tests: see [Technique 1: concurrency sweep as a shape test](Performance-Profiling#user-content-technique-1-concurrency-sweep-as-a-shape-test).

Median of **3** repeats on matched 4 vCPU / 16 GiB runners @ `edac0f82f` ([49082715998](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082715998)). Slow consumer = 256 KiB GET, 16 KiB read + 8 ms sleep. Early response = 64 KiB POST, origin writes after 8 KiB. Duplex HTTP/2 = overlapping 64 KiB POST on H2 TLS↔H2 TLS. WebSocket row = H1 Upgrade echo round-trips/sec (not RFC 8441; see WebSocket RFC 8441 table below). Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.

Lossy-link runs (slow **network**) are already published above; they are not a slow **app** reader.

#### Windows


*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Scenario | Client | Origin | TWP | nginx | YARP |
|---|---|---|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **256**<br><sub>(104 MiB / 4.0% CPU · 64 MiB/s · 622.8 µs CPU/req)</sub> | **241**<br><sub>(148 MiB / 17.3% CPU · 60 MiB/s · 2872.8 µs CPU/req)</sub> | **248**<br><sub>(123 MiB / 3.4% CPU · 62 MiB/s · 546.8 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | **248**<br><sub>(142 MiB / 7.2% CPU · 62 MiB/s · 1160.6 µs CPU/req)</sub> | **153**<br><sub>(145 MiB / 24.8% CPU · 38 MiB/s · 6453.7 µs CPU/req)</sub> | 🥇 **249**<br><sub>(122 MiB / 7.1% CPU · 62 MiB/s · 1137.3 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **247**<br><sub>(141 MiB / 25.1% CPU · 62 MiB/s · 4064.7 µs CPU/req)</sub> | *Not possible (no QUIC)* | **68**<br><sub>(164 MiB / 48.5% CPU · 17 MiB/s · 28451.6 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **8,444**<br><sub>(122 MiB / 42.7% CPU · 1,055 MiB/s · 202.1 µs CPU/req)</sub> | **483**<br><sub>(146 MiB / 24.7% CPU · 60 MiB/s · 2048.4 µs CPU/req)</sub> | **5,713**<br><sub>(137 MiB / 56.0% CPU · 714 MiB/s · 392.3 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | **3,799**<br><sub>(181 MiB / 50.1% CPU · 475 MiB/s · 527.6 µs CPU/req)</sub> | **373**<br><sub>(149 MiB / 24.6% CPU · 47 MiB/s · 2638.4 µs CPU/req)</sub> | 🥇 **3,884**<br><sub>(137 MiB / 49.6% CPU · 486 MiB/s · 511.0 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **1,119**<br><sub>(162 MiB / 48.6% CPU · 140 MiB/s · 1739.2 µs CPU/req)</sub> | *Not possible (no QUIC)* | **1,050**<br><sub>(195 MiB / 54.9% CPU · 131 MiB/s · 2092.2 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) † | HTTP/2 · plain | HTTP/1 · plain | 🥇 **333**<br><sub>(129 MiB / 10.2% CPU · 83 MiB/s · 1220.3 µs CPU/req)</sub> | **248**<br><sub>(131 MiB / 5.7% CPU · 62 MiB/s · 911.3 µs CPU/req)</sub> | **242**<br><sub>(111 MiB / 11.9% CPU · 60 MiB/s · 1970.2 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/2 · TLS | **248**<br><sub>(176 MiB / 6.6% CPU · 62 MiB/s · 1067.9 µs CPU/req)</sub> | *Not possible* | 🥇 **248**<br><sub>(155 MiB / 6.8% CPU · 62 MiB/s · 1090.3 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **2,730**<br><sub>(124 MiB / 38.7% CPU · 341 MiB/s · 567.2 µs CPU/req)</sub> | *Not possible* | **2,705**<br><sub>(182 MiB / 55.8% CPU · 338 MiB/s · 824.6 µs CPU/req)</sub> |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | **3,162**<br><sub>(123 MiB / 34.8% CPU · 395 MiB/s · 439.9 µs CPU/req)</sub> | *Not possible* | 🥇 **3,521**<br><sub>(169 MiB / 55.5% CPU · 440 MiB/s · 630.9 µs CPU/req)</sub> |
| Duplex (WebSocket / H1 Upgrade) | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **29,566**<br><sub>(92 MiB / 41.0% CPU · 55.5 µs CPU/req)</sub> | **25,540**<br><sub>(147 MiB / 24.4% CPU · 38.3 µs CPU/req)</sub> | **28,783**<br><sub>(94 MiB / 46.5% CPU · 64.6 µs CPU/req)</sub> |

#### Linux


| Scenario | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | **471**<br><sub>(72 MiB / 8.5% CPU · 118 MiB/s · 724.6 µs CPU/req)</sub> | **473**<br><sub>(41 MiB / 15.2% CPU · 118 MiB/s · 1286.6 µs CPU/req)</sub> | 🥇 **474**<br><sub>(51 MiB / 5.4% CPU · 118 MiB/s · 454.2 µs CPU/req)</sub> | **473**<br><sub>(95 MiB / 7.4% CPU · 118 MiB/s · 623.8 µs CPU/req)</sub> | **468**<br><sub>(114 MiB / 12.3% CPU · 117 MiB/s · 1054.7 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | **480**<br><sub>(131 MiB / 12.1% CPU · 120 MiB/s · 1004.2 µs CPU/req)</sub> | **480**<br><sub>(40 MiB / 12.3% CPU · 120 MiB/s · 1022.7 µs CPU/req)</sub> | **480**<br><sub>(50 MiB / 7.6% CPU · 120 MiB/s · 633.2 µs CPU/req)</sub> | 🥇 **481**<br><sub>(102 MiB / 7.0% CPU · 120 MiB/s · 584.9 µs CPU/req)</sub> | **481**<br><sub>(104 MiB / 13.3% CPU · 120 MiB/s · 1106.9 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **480**<br><sub>(124 MiB / 15.8% CPU · 120 MiB/s · 1315.5 µs CPU/req)</sub> | **479**<br><sub>(52 MiB / 9.8% CPU · 120 MiB/s · 821.9 µs CPU/req)</sub> | **480**<br><sub>(56 MiB / 5.8% CPU · 120 MiB/s · 482.1 µs CPU/req)</sub> | **479**<br><sub>(110 MiB / 13.7% CPU · 120 MiB/s · 1142.4 µs CPU/req)</sub> | **473**<br><sub>(156 MiB / 44.7% CPU · 118 MiB/s · 3785.1 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | **7,833**<br><sub>(112 MiB / 46.5% CPU · 979 MiB/s · 237.7 µs CPU/req)</sub> | **6,765**<br><sub>(41 MiB / 46.3% CPU · 846 MiB/s · 273.7 µs CPU/req)</sub> | 🥇 **8,616**<br><sub>(55 MiB / 44.2% CPU · 1,077 MiB/s · 205.3 µs CPU/req)</sub> | **0**<br><sub>(peak 64 · 88 MiB / 2.7% CPU)</sub> | **5,392**<br><sub>(133 MiB / 55.4% CPU · 674 MiB/s · 411.0 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | **7,342**<br><sub>(186 MiB / 47.1% CPU · 918 MiB/s · 256.8 µs CPU/req)</sub> | **8,614**<br><sub>(46 MiB / 40.3% CPU · 1,077 MiB/s · 187.0 µs CPU/req)</sub> | 🥇 **9,090**<br><sub>(55 MiB / 41.4% CPU · 1,136 MiB/s · 182.2 µs CPU/req)</sub> | **0**<br><sub>(peak 8,260 · 100 MiB / 43.6% CPU)</sub> | **6,889**<br><sub>(134 MiB / 50.5% CPU · 861 MiB/s · 293.2 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | **1,664**<br><sub>(148 MiB / 37.7% CPU · 208 MiB/s · 906.9 µs CPU/req)</sub> | **1,417**<br><sub>(53 MiB / 33.7% CPU · 177 MiB/s · 950.4 µs CPU/req)</sub> | 🥇 **2,664**<br><sub>(60 MiB / 37.9% CPU · 333 MiB/s · 569.1 µs CPU/req)</sub> | **0**<br><sub>(89 MiB / 0.3% CPU)</sub> | **1,984**<br><sub>(231 MiB / 48.6% CPU · 248 MiB/s · 979.7 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) † | HTTP/2 · plain | HTTP/1 · plain | **480**<br><sub>(106 MiB / 10.1% CPU · 120 MiB/s · 838.5 µs CPU/req)</sub> | **480**<br><sub>(34 MiB / 5.5% CPU · 120 MiB/s · 460.9 µs CPU/req)</sub> | 🥇 **481**<br><sub>(41 MiB / 3.0% CPU · 120 MiB/s · 247.0 µs CPU/req)</sub> | **480**<br><sub>(100 MiB / 4.3% CPU · 120 MiB/s · 361.7 µs CPU/req)</sub> | **480**<br><sub>(105 MiB / 12.9% CPU · 120 MiB/s · 1072.1 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **480**<br><sub>(162 MiB / 12.7% CPU · 120 MiB/s · 1059.6 µs CPU/req)</sub> | *Not possible* | **480**<br><sub>(60 MiB / 7.2% CPU · 120 MiB/s · 599.0 µs CPU/req)</sub> | **480**<br><sub>(98 MiB / 7.6% CPU · 120 MiB/s · 632.5 µs CPU/req)</sub> | **480**<br><sub>(132 MiB / 15.0% CPU · 120 MiB/s · 1251.1 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/2 · TLS | **0**<br><sub>(peak 3,381 · 231 MiB / 42.7% CPU)</sub> | *Not possible* | **3,346**<br><sub>(peak 3,527 · 50 MiB / 36.1% CPU · 418 MiB/s · 431.6 µs CPU/req)</sub> | **0**<br><sub>(peak 3,614 · 103 MiB / 34.5% CPU)</sub> | 🥇 **3,958**<br><sub>(180 MiB / 50.3% CPU · 495 MiB/s · 508.0 µs CPU/req)</sub> |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | **0**<br><sub>(peak 4,719 · 228 MiB / 41.6% CPU)</sub> | *Not possible* | **4,162**<br><sub>(49 MiB / 34.1% CPU · 520 MiB/s · 327.3 µs CPU/req)</sub> | **0**<br><sub>(peak 4,411 · 101 MiB / 32.5% CPU)</sub> | 🥇 **4,856**<br><sub>(188 MiB / 47.2% CPU · 607 MiB/s · 389.2 µs CPU/req)</sub> |
| Duplex (WebSocket / H1 Upgrade) | HTTP/1 · TLS | HTTP/1 · plain | **63,240**<br><sub>(81 MiB / 38.6% CPU · 24.4 µs CPU/req)</sub> | 🥇 **87,950**<br><sub>(42 MiB / 30.8% CPU · 14.0 µs CPU/req)</sub> | **82,554**<br><sub>(48 MiB / 34.2% CPU · 16.6 µs CPU/req)</sub> | **76,425**<br><sub>(85 MiB / 37.0% CPU · 19.4 µs CPU/req)</sub> | **53,152**<br><sub>(78 MiB / 40.0% CPU · 30.1 µs CPU/req)</sub> |

#### macOS

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `edac0f82f`. Source: Actions [49082715998](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082715998) (`compare-arch`). Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.

| Scenario | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **164**<br><sub>(158 MiB / 11.2% CPU · 41 MiB/s · 2059.3 µs CPU/req)</sub> | **120**<br><sub>(97 MiB / 6.0% CPU · 30 MiB/s · 1491.2 µs CPU/req)</sub> | **138**<br><sub>(113 MiB / 12.2% CPU · 35 MiB/s · 2652.7 µs CPU/req)</sub> | **116**<br><sub>(146 MiB / 13.4% CPU · 29 MiB/s · 3473.3 µs CPU/req)</sub> | **126**<br><sub>(208 MiB / 20.2% CPU · 31 MiB/s · 4836.8 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | **173**<br><sub>(154 MiB / 12.8% CPU · 22 MiB/s · 2220.9 µs CPU/req)</sub> | 🥇 **1,364**<br><sub>(100 MiB / 22.2% CPU · 170 MiB/s · 489.5 µs CPU/req)</sub> | **590**<br><sub>(123 MiB / 27.2% CPU · 74 MiB/s · 1383.1 µs CPU/req)</sub> | **996**<br><sub>(131 MiB / 39.6% CPU · 124 MiB/s · 1192.2 µs CPU/req)</sub> | **812**<br><sub>(243 MiB / 36.6% CPU · 102 MiB/s · 1353.4 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) † | HTTP/2 · plain | HTTP/1 · plain | **112**<br><sub>(156 MiB / 5.7% CPU · 28 MiB/s · 1524.2 µs CPU/req)</sub> | **97**<br><sub>(74 MiB / 1.0% CPU · 24 MiB/s · 319.5 µs CPU/req)</sub> | **111**<br><sub>(103 MiB / 1.3% CPU · 28 MiB/s · 350.7 µs CPU/req)</sub> | **91**<br><sub>(146 MiB / 1.2% CPU · 23 MiB/s · 389.9 µs CPU/req)</sub> | 🥇 **112**<br><sub>(144 MiB / 7.4% CPU · 28 MiB/s · 1983.9 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| Duplex (WebSocket / H1 Upgrade) | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

Slow consumer is sleep-bound; H1/H2/H3 sit in the same band. Prefer the ratio columns for early-response, duplex, and WebSocket rows.

### TLS termination cost (H1 TLS → cleartext origin)

Isolates keep-alive tiny GET vs **new connection per request** (handshake-dominated) vs keep-alive **256 KiB**. Product comparison uses RPS and end-to-end latency; TWP can also capture `ClientTlsTiming` when `TWP_RPS_CAPTURE_TLS=1` (child process) — nginx/YARP have no equivalent hook.

#### Windows

Median of **3** repeats on `windows-latest` @ `edac0f82f`. Source: Actions [49082739466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082739466). Absolute RPS on GHA swings hard; prefer **TWP÷YARP**. Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.


*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Workload | TWP | nginx | YARP |
|---|---:|---:|---:|
| Keep-alive · tiny GET | 🥇 **46,467**<br><sub>(91 MiB / 47.0% CPU · 40.4 µs CPU/req)</sub> | **30,477**<br><sub>(145 MiB / 24.7% CPU · 32.4 µs CPU/req)</sub> | **43,088**<br><sub>(111 MiB / 50.4% CPU · 46.8 µs CPU/req)</sub> |
| New-connection · tiny GET | **422**<br><sub>(peak 470 · 85 MiB / 24.7% CPU · 2340.7 µs CPU/req)</sub> | **269**<br><sub>(144 MiB / 0.9% CPU · 139.6 µs CPU/req)</sub> | 🥇 **695**<br><sub>(124 MiB / 21.1% CPU · 1215.1 µs CPU/req)</sub> |
| Keep-alive · 256 KiB GET † | 🥇 **1,457**<br><sub>(135 MiB / 28.8% CPU · 364 MiB/s · 791.2 µs CPU/req)</sub> | **0**<br><sub>(peak 144 · 146 MiB / 24.4% CPU)</sub> | **1,214**<br><sub>(131 MiB / 43.5% CPU · 304 MiB/s · 1434.0 µs CPU/req)</sub> |

#### Linux

Median of **3** repeats @ `edac0f82f`. Source: Actions [49082739466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082739466). Rows marked † are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats.


| Workload | TWP | nginx | HAProxy | Envoy | YARP |
|---|---:|---:|---:|---:|---:|
| Keep-alive · tiny GET | **29,291**<br><sub>(79 MiB / 39.3% CPU · 53.7 µs CPU/req)</sub> | 🥇 **30,753**<br><sub>(41 MiB / 41.5% CPU · 54.0 µs CPU/req)</sub> | **28,211**<br><sub>(48 MiB / 44.7% CPU · 63.4 µs CPU/req)</sub> | **16,863**<br><sub>(85 MiB / 59.4% CPU · 140.8 µs CPU/req)</sub> | **20,316**<br><sub>(94 MiB / 48.7% CPU · 95.9 µs CPU/req)</sub> |
| New-connection · tiny GET | **1,600**<br><sub>(86 MiB / 0.5% CPU · 12.5 µs CPU/req)</sub> | **1,930**<br><sub>(42 MiB)</sub> | **1,865**<br><sub>(50 MiB)</sub> | 🥇 **1,999**<br><sub>(88 MiB)</sub> | **1,832**<br><sub>(115 MiB / 0.2% CPU · 5.5 µs CPU/req)</sub> |
| Keep-alive · 256 KiB GET † | **3,075**<br><sub>(71 MiB / 21.9% CPU · 769 MiB/s · 285.0 µs CPU/req)</sub> | **3,809**<br><sub>(41 MiB / 39.2% CPU · 952 MiB/s · 411.3 µs CPU/req)</sub> | 🥇 **4,541**<br><sub>(52 MiB / 21.9% CPU · 1,135 MiB/s · 192.5 µs CPU/req)</sub> | **4,170**<br><sub>(103 MiB / 27.9% CPU · 1,042 MiB/s · 267.3 µs CPU/req)</sub> | **3,131**<br><sub>(120 MiB / 53.0% CPU · 783 MiB/s · 676.4 µs CPU/req)</sub> |

#### macOS

Median of **3** repeats on `macos-15` @ `4a97cb0d`. Source: Actions [44654011228](https://github.com/justcoding121/titanium-web-proxy/actions/runs/44654011228). These cells were not re-measured in the @ `edac0f82f` suite, whose macOS legs skip TCP TLS 1.3 (dotnet/runtime#138774).

| Workload | TWP | nginx | HAProxy | Envoy | YARP |
|---|---:|---:|---:|---:|---:|
| Keep-alive · tiny GET | 🥇 **18,819**<br><sub>(131 MiB / 31.7% CPU · 50.5 µs CPU/req)</sub> | **15,336**<br><sub>(85 MiB / 15.3% CPU · 30.0 µs CPU/req)</sub> | **15,363**<br><sub>(114 MiB / 23.1% CPU · 45.1 µs CPU/req)</sub> | **9,517**<br><sub>(123 MiB / 29.1% CPU · 91.7 µs CPU/req)</sub> | **16,532**<br><sub>(158 MiB / 29.6% CPU · 53.7 µs CPU/req)</sub> |
| New-connection · tiny GET | **110**<br><sub>(103 MiB / 0.1% CPU · 40.9 µs CPU/req)</sub> | **623**<br><sub>(85 MiB)</sub> | **608**<br><sub>(106 MiB)</sub> | 🥇 **643**<br><sub>(132 MiB / 0.1% CPU · 2.8 µs CPU/req)</sub> | **109**<br><sub>(133 MiB)</sub> |
| Keep-alive · 256 KiB GET | **2,131**<br><sub>(190 MiB / 31.0% CPU · 533 MiB/s · 436.7 µs CPU/req)</sub> | **1,384**<br><sub>(85 MiB / 18.0% CPU · 346 MiB/s · 389.3 µs CPU/req)</sub> | 🥇 **2,361**<br><sub>(119 MiB / 26.4% CPU · 590 MiB/s · 335.2 µs CPU/req)</sub> | **1,977**<br><sub>(156 MiB / 25.9% CPU · 494 MiB/s · 393.5 µs CPU/req)</sub> | **1,973**<br><sub>(191 MiB / 33.1% CPU · 493 MiB/s · 504.1 µs CPU/req)</sub> |

Prefer **TWP÷YARP** in the table. Absolute RPS on GHA swings hard. New-connection is Darwin SslStream-bound for TWP and YARP (handshake p99 SLO **500 ms** on macOS only — Win/Linux stay at **200 ms**).

## Unary gRPC (H2 TLS)

Unary Echo **RPC/s** @ c=64 over H2 TLS→H2 TLS for Titanium, YARP, nginx (`grpc_pass`), HAProxy, and Envoy (OS-possible peers only). Not folded into the architecture-sensitive tables. Median of **3** repeats. Windows and Linux @ `edac0f82f` — [49082754304](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082754304). macOS rows stay @ `4a97cb0d` (that leg was skipped: macOS TCP TLS 1.3 is blocked upstream).

| OS | Titanium | YARP | nginx | HAProxy | Envoy |
|---|---:|---:|---:|---:|---:|
| Windows | 🥇 **45,868**<br><sub>(114 MiB / 30.7% CPU · 26.8 µs CPU/req)</sub> | **30,141**<br><sub>(137 MiB / 45.5% CPU · 60.3 µs CPU/req)</sub> | **0**<br><sub>(148 MiB / 24.6% CPU)</sub> | *Not possible* | *Not possible* |
| Linux | 🥇 **35,996**<br><sub>(108 MiB / 26.7% CPU · 29.6 µs CPU/req)</sub> | **22,141**<br><sub>(109 MiB / 38.4% CPU · 69.3 µs CPU/req)</sub> | **0**<br><sub>(50 MiB / 45.4% CPU)</sub> | **18,922**<br><sub>(47 MiB / 42.8% CPU · 90.5 µs CPU/req)</sub> | **20,136**<br><sub>(84 MiB / 52.7% CPU · 104.6 µs CPU/req)</sub> |
| macOS | 🥇 **15,751**<br><sub>(177 MiB / 19.8% CPU · 37.8 µs CPU/req)</sub> | **14,312**<br><sub>(185 MiB / 35.6% CPU · 74.6 µs CPU/req)</sub> | **0**<br><sub>(85 MiB / 3.0% CPU)</sub> | **0**<br><sub>(109 MiB / 19.3% CPU)</sub> | **15,190**<br><sub>(121 MiB / 30.4% CPU · 59.9 µs CPU/req)</sub> |

## Unary gRPC (H2 TLS → h2c)

Unary Echo **RPC/s** @ c=64 over **H2 TLS → h2c** (edge TLS, cleartext H2 origin). Peers: Titanium, YARP, HAProxy, Envoy. Mode: `compare-grpc` (`*-grpc-h2c`). Median of **3** repeats. Windows and Linux @ `edac0f82f` — [49082754304](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082754304). macOS rows stay @ `4a97cb0d` (that leg was skipped: macOS TCP TLS 1.3 is blocked upstream).

*Not possible:* **nginx** column omitted (no H2 upstream).

| OS | Titanium | YARP | HAProxy | Envoy |
|---|---:|---:|---:|---:|
| Windows | 🥇 **37,890**<br><sub>(117 MiB / 29.9% CPU · 31.5 µs CPU/req)</sub> | **25,917**<br><sub>(132 MiB / 46.4% CPU · 71.7 µs CPU/req)</sub> | *Not possible* | *Not possible* |
| Linux | 🥇 **52,781**<br><sub>(111 MiB / 26.0% CPU · 19.7 µs CPU/req)</sub> | **30,443**<br><sub>(114 MiB / 39.7% CPU · 52.2 µs CPU/req)</sub> | **34,225**<br><sub>(47 MiB / 35.3% CPU · 41.2 µs CPU/req)</sub> | **30,360**<br><sub>(84 MiB / 49.7% CPU · 65.5 µs CPU/req)</sub> |
| macOS | 🥇 **18,100**<br><sub>(178 MiB / 29.0% CPU · 48.0 µs CPU/req)</sub> | **17,795**<br><sub>(183 MiB / 31.1% CPU · 52.5 µs CPU/req)</sub> | **12,050**<br><sub>(123 MiB / 23.0% CPU · 57.3 µs CPU/req)</sub> | **14,932**<br><sub>(120 MiB / 28.3% CPU · 56.8 µs CPU/req)</sub> |

## WebSocket (H1 TLS → H1 TLS)

WebSocket echo round-trips/sec over **dual-TLS** H1 (`proxy_ssl` style). Mode: `compare-ws-h1tls` (`*-duplex-ws-h1tls`). Median of **3** repeats. Windows and Linux @ `edac0f82f` — [49082764493](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082764493). macOS rows stay @ `4a97cb0d` (that leg was skipped: macOS TCP TLS 1.3 is blocked upstream).

| OS | Titanium | YARP | nginx | HAProxy | Envoy |
|---|---:|---:|---:|---:|---:|
| Windows | 🥇 **17,035**<br><sub>(103 MiB / 41.3% CPU · 97.0 µs CPU/req)</sub> | **16,527**<br><sub>(96 MiB / 46.1% CPU · 111.5 µs CPU/req)</sub> | **10,240**<br><sub>(145 MiB / 24.6% CPU · 95.9 µs CPU/req)</sub> | *Not possible* | *Not possible* |
| Linux | **36,909**<br><sub>(93 MiB / 37.9% CPU · 41.0 µs CPU/req)</sub> | **32,201**<br><sub>(90 MiB / 41.4% CPU · 51.4 µs CPU/req)</sub> | 🥇 **44,414**<br><sub>(45 MiB / 35.4% CPU · 31.9 µs CPU/req)</sub> | **41,805**<br><sub>(49 MiB / 38.2% CPU · 36.6 µs CPU/req)</sub> | **40,722**<br><sub>(85 MiB / 37.9% CPU · 37.2 µs CPU/req)</sub> |
| macOS | **13,551**<br><sub>(134 MiB / 27.3% CPU · 60.4 µs CPU/req)</sub> | **15,210**<br><sub>(162 MiB / 26.3% CPU · 52.0 µs CPU/req)</sub> | **14,510**<br><sub>(93 MiB / 11.7% CPU · 24.1 µs CPU/req)</sub> | 🥇 **15,939**<br><sub>(110 MiB / 19.1% CPU · 36.0 µs CPU/req)</sub> | **15,396**<br><sub>(123 MiB / 19.5% CPU · 38.1 µs CPU/req)</sub> |

## WebSocket (H2 TLS 8441 → H1)

WebSocket echo over **RFC 8441** extended CONNECT (H2 TLS client → H1 plain origin). Mode: `compare-ws-h2` (`*-duplex-ws-h2`).

The probe client sets `NoDelay` and writes each HTTP/2 frame as one TLS record. Median of **3** repeats. Windows and Linux @ `edac0f82f` — [49082774768](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082774768). macOS rows stay @ `4a97cb0d` (that leg was skipped: macOS TCP TLS 1.3 is blocked upstream).

*Not possible:* **nginx** column omitted (no RFC 8441 extended CONNECT).

| OS | Titanium | YARP | HAProxy | Envoy |
|---|---:|---:|---:|---:|
| Windows | 🥇 **13,850**<br><sub>(134 MiB / 35.1% CPU · 101.5 µs CPU/req)</sub> | **0**<br><sub>(273 MiB / 16.5% CPU)</sub> | *Not possible* | *Not possible* |
| Linux | 🥇 **26,408**<br><sub>(135 MiB / 39.0% CPU · 59.0 µs CPU/req)</sub> | **0**<br><sub>(568 MiB / 49.1% CPU)</sub> | **24,345**<br><sub>(48 MiB / 41.0% CPU · 67.3 µs CPU/req)</sub> | **0**<br><sub>(83 MiB / 0.6% CPU)</sub> |
| macOS | 🥇 **19,269**<br><sub>(220 MiB / 33.8% CPU · 52.6 µs CPU/req)</sub> | **0**<br><sub>(179 MiB / 11.8% CPU)</sub> | **13,037**<br><sub>(107 MiB / 20.7% CPU · 47.7 µs CPU/req)</sub> | **0**<br><sub>(116 MiB / 0.5% CPU)</sub> |

## Other measurements

| What | Result |
|---|---|
| HTTPS TTFB vs direct (median, 14 hosts) | Cold **≈ parity** (−1 ms); warm **−25 ms** (proxy faster) |
| HTTP/1 loopback GET (no body intercept) | **~128 µs**, **~9.9 KB** allocated / request |
| Basic example footprint (Release, after load) | **~74 MB** working set · **~24–29 MB** private bytes |

```powershell
dotnet run -c Release --project benchmarks/Titanium.Web.Proxy.Benchmarks -- --filter '*Throughput*'
```

Local laptop BDN @ `9d7c2966` (Release):

| Benchmark | Setup | Mean | Allocated / op |
|---|---|---:|---:|
| HTTP/1 GET through proxy | Passthrough | **128 µs** | **9.9 KB** |
| HTTP/2 multiplexed GETs | 10 concurrent streams | **253 µs** / batch | **~4.4 KB** / request |

## Raising limits on large hosts

There is **no artificial upper clamp** on server defaults. Per-endpoint overrides:

| Knob | Scope | Default | Override |
|---|---|---|---|
| `ProxyServer.MaxCachedConnections` | process, per upstream host | 128 | any ≥ 1 |
| `ProxyEndPoint.MaxCachedConnections` | endpoint → pool depth for that EP’s sessions | null (use server) | e.g. `256` on reverse EP |
| `ProxyEndPoint.MaxConcurrentClients` | endpoint admission | null (off) | any ≥ 1 |
| `ResourceLimits.MaxConcurrentStreamsPerConnection` | H2 streams | 256 | `ProxyResourceLimits.Create(...)` |
| `TransparentQuicProxyEndPoint.MaxInboundBidirectionalStreams` | H3 | 100 (probe uses 256) | property on EP |
| `ForwardCleartext` | transparent TLS terminate | false | `true` + decrypt |

```csharp
proxy.MaxCachedConnections = 512;
proxy.ResourceLimits = ProxyResourceLimits.Create(
    /* … */,
    maxConcurrentStreamsPerConnection: 1000,
    maxCachedConnectionsPerHost: 512,
    /* … */);

var ep = new TransparentProxyEndPoint(IPAddress.Any, 443, decryptSsl: true)
{
    ForwardHost = "127.0.0.1",
    ForwardPort = 8080,
    ForwardCleartext = true,
    MaxCachedConnections = 256,
    GenericCertificateName = "example.com"
};
ep.BeforeSslAuthenticate += (_, a) =>
{
    a.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
    a.AllowHttpProtocolTranslation = true; // HTTP/2 client → HTTP/1 origin
    return Task.CompletedTask;
};
```

## Maintainer notes

CI cadence, shards, paste scripts, and gate floors for people refreshing these tables. Consumers can skip this section.

### Tiered cadence

| Tier | Mode | When |
|------|------|------|
| Daily / per-PR | `compare-spot` | minutes |
| Milestone | `compare-terminate` / `compare-matrix` | ~1–2h |
| Editions | `compare-editions` | Linux only; one job per wiki row (feature arm + its baseline) |
| Pre-wiki smoke | `compare-product-smoke` (Linux, `repeats=1`) | ~30–60 min; required before full product |
| Release / wiki | `compare-product` reverse via [RPS suite](https://github.com/justcoding121/titanium-web-proxy/blob/develop/.github/workflows/rps-suite.yml) | one job per wiki row on Win/Linux/macOS; MITM arms (`twp-mitm-*`) on Linux only, same job as that row's reverse peers |
| Unary gRPC | `compare-grpc` | one job per row (H2 TLS and h2c) on Win/Linux/macOS |
| WebSocket dual-TLS | `compare-ws-h1tls` | one row, three OS |
| WebSocket RFC 8441 | `compare-ws-h2` | one row, three OS (nginx N/A) |
| Heavier tables | `compare-bodies`, `post`, `lossy`, `arch`, `tls-cost`, `compare-saturation` | one suite run each, one job per row, on Win/Linux/macOS |

See [PERF-GATES.md](https://github.com/justcoding121/titanium-web-proxy/blob/develop/tools/RpsLoadProbe/PERF-GATES.md).

### Core and exotic tiers

`rps-suite.yml` takes `tier: core | exotic | all` (default `core`). Per mode, `core ∪ exotic` is every comparison group and the two sets are disjoint, so a core run plus an exotic run covers the whole mode. `core` is the headline set the published tables read and it is dispatched with concurrency `16,64` and `repeats=3`; `exotic` is the long tail, dispatched with concurrency `64` and `repeats=1`, and its rows carry **†** on this page. `compare-saturation` is unsharded and always keeps the full `8,16,32,64` ladder. `--tier` is applied before `--arm-shard`, so shard keys name the same rows either way; `validate-arm-shards.ps1` asserts the partition, the disjointness, and the batching coverage locally.

### Arm shards (comparison groups)

`--arm-shard` takes a comparison-group key (`h1c-h1c`, from `--print-groups`), not an `i/n` index, so a re-run measures the same row after a peer install flake. `i/n` remains for smoke modes. Paste unions `rps-csv-<os>-shard-*` (`paste-compare-product-wiki.ps1 -RunIds …`). Table “Source: Actions” may list several run URLs for one table — **do not mix SHAs**. A single-row leg allows **60** minutes of ramp and **75** minutes overall. Free GitHub accounts run **20** jobs at once, **5** of them macOS. Give a full suite a quiet window: do not push pull requests or start other macOS jobs while it runs. Re-run infrastructure failures only (`gh run rerun --failed`). A failed gate is a finding and is never re-rolled; publish the last attempt, never the best of several. The RPS tables on this page are @ `edac0f82f` (net10.0 IL on .NET **11.0.0**), measured with the tiered suite: `core` rows are median of **3** repeats at c = 16 and 64; `exotic` rows are one repeat at c = 64 and carry **†**. Runs: `compare-product` core [49080329699](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080329699) + exotic [49086116466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086116466), saturation [49080340085](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080340085), bodies core [49080350877](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080350877) + exotic [49086127467](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086127467), POST core [49080361025](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080361025) + exotic [49086138836](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086138836), lossy core [49082727481](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082727481) + exotic [49086164270](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086164270), arch core [49082715998](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082715998) + exotic [49086154286](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086154286), TLS cost core [49082739466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082739466) + exotic [49086174976](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086174976), gRPC [49082754304](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082754304), WebSocket H1 TLS [49082764493](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082764493), WebSocket H2 [49082774768](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082774768), editions core [49086105657](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086105657) + exotic [49086184405](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086184405). 17 of the 18 runs were green (closest-peer **0.40**, MITM **0.25**, editions **0.50**). `compare-arch` core was **red on a real gate miss**, not infra: on `macos-15` the `h3-h1c-early64k` shard measured Titanium **172.9** rps against a **590** rps closest peer, ratio **0.293** against the **0.40** bar ([49082715998](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082715998)). Those cells are published as measured and were not re-rolled. macOS TCP TLS 1.3 cells are *Not measured* in this suite (dotnet/runtime#138774); cleartext and HTTP/3 rows were measured. gRPC and WebSocket macOS cells that remain on the page are the prior @ `4a97cb0d` numbers, called out in those section intros, and the TLS-cost macOS block is likewise the prior @ `4a97cb0d` run. TWP MITM arms run on Linux only. `compare-editions` (CLI and Plus) runs on Linux only. `compare-spot` on pull requests to beta and stable stays on all three OS. The historical v2 MITM note below the product tables stays @ `41f4adee` because those run ids are from that fix, not this re-measure.

One wiki row = one GHA job’s Client×Origin cell set: TWP + YARP + nginx + HAProxy + Envoy (when the OS can run them) stay on the **same VM**. On Linux that job also runs TWP Lite and Full, so **Lite÷Reverse** stays a same-job ratio. Windows and macOS product jobs omit `twp-mitm-*`. Shards split **rows**, not individual proxies — so **TWP÷YARP** remains a same-job ratio. Do not compare **absolute** RPS across shards (different VMs).

### Gate thresholds

- Reverse product signal: **TWP ÷ closest peer ≥ 0.40** (the peer among YARP, nginx, HAProxy, and Envoy whose sustain is nearest). Heavier, lossy, arch, and gRPC use the same **0.40** floor. Edition CLI/Plus ratios floor at **0.50**.
- MITM overhead: **Lite÷Reverse ≥ 0.25** and **Full÷Reverse ≥ 0.25** (median of 3 GHA runs @ c=64). Absolute RPS moves with runner heat; ratios are the claim.
- Interception mode uses a single origin HTTP/2 connection per authority.
- Editions: see [PERF-GATES.md](https://github.com/justcoding121/titanium-web-proxy/blob/develop/tools/RpsLoadProbe/PERF-GATES.md) and `validate-edition-gates.ps1`.

### Paste / regenerate

Product refresh and heavier tables:

```powershell
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-product
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-editions
pwsh tools/RpsLoadProbe/validate-edition-gates.ps1 -CsvPath tools/RpsLoadProbe/results/rps-ramp-*.csv
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-bodies
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-post
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-lossy
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-tls-cost
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-arch
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-saturation
```

Refresh this page from a finished suite (artifacts laid out under `tools/RpsLoadProbe/results/gha-dl/<runId>/`):

```powershell
# core + exotic tiers of every mode; the marker script appends the † to exotic-only rows
pwsh tools/RpsLoadProbe/paste-compare-product-wiki.ps1 -RunIds "<coreId>,<exoticId>" -HeadSha <sha> -PrimaryRunId <coreId>
pwsh tools/RpsLoadProbe/apply-wiki-paste.ps1 -PasteFile tools/RpsLoadProbe/results/wiki-paste-out.txt -HeadSha <sha> -PrimaryRunId <coreId>
python tools/RpsLoadProbe/paste-heavier-wiki.py --head-sha <sha> --saturation <id> --bodies <core>,<exotic> --post <core>,<exotic> --lossy <core>,<exotic> --tls <core>,<exotic> --arch <core>,<exotic>
python tools/RpsLoadProbe/paste-grpc-ws-wiki.py --apply --head-sha <sha> --primary-run-id <id> --grpc-root <id> --ws-h1tls-root <id> --ws-h2-root <id>
python tools/RpsLoadProbe/paste-editions-wiki.py --run <coreId> --exotic-run <exoticId> --head-sha <sha>
python tools/RpsLoadProbe/mark-tier-rows.py --core-run <coreId> --exotic-run <exoticId>
python tools/RpsLoadProbe/render-practical-charts.py --results-root ... --out-dir wiki/images --title-suffix "@ <sha>"
```

`mark-tier-rows.py` compares the arms present in the core and exotic artifacts, so a row that only exists in the exotic tier (one repeat at c=64) is marked rather than silently mixed in with the median-of-3 core rows.

Harness details: [RpsLoadProbe](https://github.com/justcoding121/titanium-web-proxy/tree/develop/tools/RpsLoadProbe). The harness does not disable TWP safety that peers also skip, and it does not retune to pass gates ([PERF-GATES.md](https://github.com/justcoding121/titanium-web-proxy/blob/develop/tools/RpsLoadProbe/PERF-GATES.md)). MITM leaf keys are a shared RSA/ECDSA pair per `CertificateManager` (intentional RPS tradeoff).
