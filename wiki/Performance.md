Throughput and footprint of **Titanium** as a reverse / edge proxy and as a decrypting (**MITM**) proxy, measured on the same harness against **YARP**, **nginx**, **HAProxy**, and **Envoy** where each OS can run them.

**RPS** is requests per second (gRPC tables use **RPC/s**). Numbers are Release builds on matched GitHub-hosted runners: Windows and Linux at **4 vCPU / 16 GiB**, macOS at **`macos-15` Apple Silicon 3-core / 7 GB**. We compare products within an OS, not OS against OS, so read within one table — absolute RPS is not comparable across operating systems. *Not possible* means that product cannot run that path on that OS; *Not measured* means the path exists but no published number yet.

For pooling knobs and certificate first-visit tuning, see [Performance and pooling](Home#user-content-performance-and-pooling). Only GitHub Actions medians are published here; cool-paired local runs are for pre-CI validation and are not comparable to these tables.

## Why this comparison is fair

- Same load generator, same origin process, and the same warmup / measure windows (2s / 8s) with the same concurrency ramp (8, 16, 32, 64).
- Every reverse arm is three OS processes: load generator + origin + proxy. Origin-direct omits the proxy; peers are never in-process with the client.
- Same runner class per table (`windows-latest` / `ubuntu-26.04` / `macos-15`). Laptop numbers are never mixed into these tables.
- Peers use equivalent TLS/ALPN and streaming-friendly settings on the same loopback shape. HAProxy and Envoy are Linux/macOS only — *Not possible* on Windows, so their columns are omitted there.
- MITM (HTTPS decryption with forged certificates) is Titanium-only; peers cannot MITM. The published MITM table is Linux only. It shows Titanium MITM overhead versus its own reverse path on the same wires.
- **Tiny keep-alive GET** (~56-byte JSON) is the industry RPS shape (same class as wrk / TechEmpower). It is also real for small JSON APIs and health checks.
- **HTTP/2 and HTTP/3** spread that concurrency across `min(concurrency, max(4 × cores, 16))` client connections, the same connection count h2load and wrk fix with `-c`. On these 4 vCPU runners that is 8, 16, 16, and 16 connections at c = 8, 16, 32, 64.
- **Same-protocol H2↔H2 / H3↔H3** on that shape is Titanium’s **best case**: with interception off, Titanium copies frames instead of decoding and re-encoding headers (peers do a full HTTP decode). Medals there are not the typical reverse-proxy job.
- **Typical reverse** is H1 TLS→H1 or H2→H1 (~1.1× YARP on Win/Linux tiny GET). With **larger bodies**, see [Heavier reverse](#user-content-heavier-reverse-workloads) (@ `db08dbfe6`).
- **Adaptive pools, same caps.** TWP origin pools adapt from 1 connection under low concurrency up to 4 for HTTP/2 and HTTP/3 (`MaxOriginHttp2ConnectionsPerAuthority` and `MaxOriginQuicConnectionsPerAuthority`). That is the same idea as YARP `EnableMultipleHttp2Connections = true` and the per-worker pools in Envoy, NGINX, and HAProxy. The load generator uses one handler per client connection. The MITM relay stays at one origin connection.

## What the charts measure

The managed stacks (`Titanium.Tls` and `Titanium.Quic`) are the product default. Every future RPS run, and every chart on this page, uses that default on Windows, Linux, and macOS. A platform spotcheck (`SslStream` and MsQuic) uses the probe flag `--platform-stack` with the same pool caps. Those spotchecks are a **Platform/Managed** column (platform sustain divided by managed sustain) so a platform regression is visible without doubling the full matrix. The chart renderer keeps plotting the managed TWP bars.

## How to read the tables

- Bold RPS is **sustain** (last concurrency that still met error/latency SLOs). When peak differs, it appears in the same cell as `<sub>(peak N · …)</sub>` with memory/CPU. When sustain equals peak, peak is omitted. Footnotes also include microseconds of CPU per request when CPU was sampled.
- The MiB figure sums the sampled process tree (the proxy child and its descendants; origin-direct samples the origin child). Linux uses PSS from `smaps_rollup`, and falls back to VmRSS when that file is unavailable. macOS and Windows sum Working Set. It is a level during the measure window, not a delta over an idle baseline. Microseconds of CPU per request use `sample_cpu_count` from that same row (100% is the whole machine).
- 🥇 = best among OS-possible peers on that row (highest sustain RPS; on a tie, lower memory then lower CPU%). On 64 KiB and 256 KiB rows the medal follows goodput (sustain RPS × request and response bytes). On tiny Reverse that is Titanium / nginx / YARP (plus HAProxy / Envoy on Linux/macOS). The same rule applies to heavier reverse, architecture-sensitive, TLS-cost, gRPC, and WebSocket peer tables. Gold on tiny GET is that frame-copy best case, not “Titanium is 1.7× on all reverse.” For larger-body H2→H2, see the [heavier tables](#user-content-heavier-reverse-workloads).
- **MITM** is published on Linux only (Titanium-only, no peer medal). **Lite÷Reverse** / **Full÷Reverse** = Titanium MITM sustain ÷ Titanium reverse sustain on the same Client×Origin pair — the overhead of decrypting and intercepting versus bare reverse, not versus nginx or YARP.
- *Not possible* = cannot do that path. *Not measured* = path exists but no published number yet. When every row would be *Not possible* for a peer, that column is omitted and a note above the table explains why.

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

All three OS use public-repo GitHub-hosted runners: **Windows / Linux** at **4 vCPU / 16 GiB / 14 GB SSD**, **macOS** at **`macos-15` Apple Silicon (M1) 3-core / 7 GB** (pinned, not `macos-latest`). macOS is Apple Silicon because that is what Mac users run today; the runner sizes differ, which is fine because we compare products within an OS. Same harness knobs: warmup 2s / measure 8s; concurrency 8, 16, 32, 64; median of 3 repeats. Prefer Titanium÷YARP / Titanium÷nginx ratios over absolute RPS.

HTTP/2 and HTTP/3 open `min(concurrency, max(4 × cores, 16))` client connections, one `SocketsHttpHandler` each. On the 4 vCPU runners that is 8, 16, 16, and 16 connections at c = 8, 16, 32, 64. HTTP/1 stays one connection per in-flight request. The generator is in-process .NET `SocketsHttpHandler` on the same machine as the origin and the proxy. Client, origin, and proxy share those cores, so the proxy's CPU share stays below a full box.

nginx TCP and TLS `listen` lines use `reuseport`. Linux and Windows keep `worker_processes auto`. macOS stays `worker_processes 1`. HAProxy `nbthread` and Envoy `--concurrency` stay at the processor count.

Large-body flow control is the same class on every peer: nginx `http2_chunk_size 16k`; HAProxy `tune.bufsize 65536` and `tune.h2.initial-window-size 65536`; Envoy stream window 65535 bytes and connection window 1 MiB. Titanium's defaults stay a 65535-byte connection window and a 16384-byte max frame.

Cells for 64 KiB and 256 KiB bodies include goodput (MiB/s) and microseconds of CPU per request. Those rows are ranked on goodput. Smaller bodies stay ranked on RPS.

On the Linux H2 TLS→H1 plain row at c=64 (16 connections, @ `db08dbfe6`), proxy CPU was about **36%** for nginx, **39%** for HAProxy, and **55%** for Envoy. Windows nginx on the same H2 client shape stayed near **25%** (one core). That measured shape is the one published here.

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

Calibration for the shared 4 vCPU loopback shape: how close client + origin are to saturated before ranking reverse peers. Tiny keep-alive GET. Median of **3** repeats @ `db08dbfe6` — [48015647738](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48015647738). Warmup 2s / measure 8s; concurrency 8, 16, 32, 64. Block A **% of origin-HttpClient** uses median **peak** RPS. Blocks B/C use peer÷YARP / ÷nginx on median peak (not % of H1 origin). **RPS cells** embed median memory / CPU for the **proxy child** plus its **full descendant tree** (serve-proxy → nginx master → workers); origin-direct samples the **origin** child. Linux memory is PSS from `smaps_rollup` (VmRSS when that file is unavailable); macOS and Windows sum Working Set. Product matrices below use matched `dotnet-httpclient` only (not bombardier).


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
| origin-direct | dotnet-httpclient | **67,820**<br><sub>(57 MiB / 48.5% CPU · 28.6 µs CPU/req)</sub> | **100.0%** |
| origin-direct-bombardier | bombardier | **56,536**<br><sub>(58 MiB / 31.0% CPU · 21.9 µs CPU/req)</sub> | **83.4%** |
| bare-reverse-http1 | dotnet-httpclient | **32,239**<br><sub>(60 MiB / 47.0% CPU · 58.3 µs CPU/req)</sub> | **47.5%** |
| nginx-reverse-http1 | dotnet-httpclient | **26,837**<br><sub>(128 MiB / 24.7% CPU · 36.9 µs CPU/req)</sub> | **39.6%** |
| yarp-reverse-http1 | dotnet-httpclient | **30,195**<br><sub>(92 MiB / 51.5% CPU · 68.3 µs CPU/req)</sub> | **44.5%** |
| twp-reverse-http1 | dotnet-httpclient | 🥇 **32,548**<br><sub>(80 MiB / 49.3% CPU · 60.5 µs CPU/req)</sub> | **48.0%** |

**Linux** (`ubuntu-26.04`)

| Arm | Generator | RPS | % of origin-HttpClient |
|---|---|---:|---:|
| origin-direct | dotnet-httpclient | **67,200**<br><sub>(48 MiB / 41.3% CPU · 24.6 µs CPU/req)</sub> | **100.0%** |
| origin-direct-bombardier | bombardier | **44,685**<br><sub>(48 MiB / 27.5% CPU · 24.6 µs CPU/req)</sub> | **66.5%** |
| bare-reverse-http1 | dotnet-httpclient | **30,087**<br><sub>(43 MiB / 39.0% CPU · 51.8 µs CPU/req)</sub> | **44.8%** |
| nginx-reverse-http1 | dotnet-httpclient | 🥇 **40,919**<br><sub>(33 MiB / 40.7% CPU · 39.7 µs CPU/req)</sub> | **60.9%** |
| yarp-reverse-http1 | dotnet-httpclient | **26,779**<br><sub>(77 MiB / 46.2% CPU · 69.1 µs CPU/req)</sub> | **39.8%** |
| twp-reverse-http1 | dotnet-httpclient | **31,631**<br><sub>(57 MiB / 43.2% CPU · 54.6 µs CPU/req)</sub> | **47.1%** |


**macOS** (`macos-15`, Apple Silicon)

| Arm | Generator | RPS | % of origin-HttpClient |
|---|---|---:|---:|
| origin-direct | dotnet-httpclient | **49,655**<br><sub>(92 MiB / 35.2% CPU · 21.3 µs CPU/req)</sub> | **100.0%** |
| origin-direct-bombardier | bombardier | **33,354**<br><sub>(92 MiB / 39.1% CPU · 35.1 µs CPU/req)</sub> | **67.2%** |
| bare-reverse-http1 | dotnet-httpclient | **24,474**<br><sub>(80 MiB / 27.4% CPU · 33.6 µs CPU/req)</sub> | **49.3%** |
| nginx-reverse-http1 | dotnet-httpclient | 🥇 **24,114**<br><sub>(68 MiB / 15.5% CPU · 19.2 µs CPU/req)</sub> | **48.6%** |
| yarp-reverse-http1 | dotnet-httpclient | **18,846**<br><sub>(142 MiB / 32.5% CPU · 51.8 µs CPU/req)</sub> | **38.0%** |
| twp-reverse-http1 | dotnet-httpclient | **20,774**<br><sub>(114 MiB / 35.5% CPU · 51.2 µs CPU/req)</sub> | **41.8%** |

On this macOS run `origin-direct` was **35.2%** CPU, so the % of origin-HttpClient column is not a ceiling when that CPU is near idle. Rank those Mac peers by RPS.

Reverse peers on Block A @ `db08dbfe6`: Windows TWP is **48.0%** of origin-direct and Linux TWP is **47.1%**. Prefer the **%** column over absolute RPS across runs. Bare and origin-direct are controls (not medal peers).

#### Block B — H2 TLS→H1

Peer ratios (÷YARP / ÷nginx) on median peak; **RPS cells** embed `(MiB / CPU%)`.

**Windows** (`windows-latest`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | **16,000**<br><sub>(145 MiB / 24.7% CPU · 61.7 µs CPU/req)</sub> | **0.44×** | **1.00×** |
| yarp-reverse-http2 | dotnet-httpclient | **36,614**<br><sub>(114 MiB / 52.5% CPU · 57.4 µs CPU/req)</sub> | **1.00×** | **2.29×** |
| twp-reverse-http2-cleartext | dotnet-httpclient | 🥇 **37,616**<br><sub>(116 MiB / 50.4% CPU · 53.6 µs CPU/req)</sub> | **1.03×** | **2.35×** |

**Linux** (`ubuntu-26.04`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | **26,437**<br><sub>(41 MiB / 42.6% CPU · 64.5 µs CPU/req)</sub> | **1.01×** | **1.00×** |
| yarp-reverse-http2 | dotnet-httpclient | **26,264**<br><sub>(88 MiB / 46.2% CPU · 70.4 µs CPU/req)</sub> | **1.00×** | **0.99×** |
| twp-reverse-http2-cleartext | dotnet-httpclient | 🥇 **26,475**<br><sub>(129 MiB / 44.0% CPU · 66.5 µs CPU/req)</sub> | **1.01×** | **1.00×** |

**macOS** (`macos-15`, Apple Silicon)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | *Not measured* | — | — |
| yarp-reverse-http2 | dotnet-httpclient | *Not measured* | — | — |
| twp-reverse-http2-cleartext | dotnet-httpclient | *Not measured* | — | — |
#### Block C — H3→H1

Same layout as Block B. Requires QuicListener. nginx needs `http_v3_module` (Windows nginx has no QUIC). HAProxy needs `USE_QUIC` (GHA Linux/macOS require it). Envoy 1.20+ includes HTTP/3.

Medals are nginx / YARP / Titanium only, from the same run as Blocks A and B ([40610501155](https://github.com/justcoding121/titanium-web-proxy/actions/runs/40610501155)).

**Windows** (`windows-latest`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http3-cleartext | dotnet-httpclient | *Not possible (no QUIC)* | — | — |
| yarp-reverse-http3-cleartext | dotnet-httpclient | **11,618**<br><sub>(161 MiB / 52.6% CPU · 181.2 µs CPU/req)</sub> | **1.00×** | — |
| twp-reverse-http3-cleartext | dotnet-httpclient | 🥇 **12,909**<br><sub>(114 MiB / 47.7% CPU · 147.9 µs CPU/req)</sub> | **1.11×** | — |

**Linux** (`ubuntu-26.04`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http3-cleartext | dotnet-httpclient | 🥇 **22,715**<br><sub>(45 MiB / 32.2% CPU · 56.6 µs CPU/req)</sub> | **1.64×** | **1.00×** |
| yarp-reverse-http3-cleartext | dotnet-httpclient | **13,839**<br><sub>(146 MiB / 46.9% CPU · 135.4 µs CPU/req)</sub> | **1.00×** | **0.61×** |
| twp-reverse-http3-cleartext | dotnet-httpclient | **16,525**<br><sub>(106 MiB / 46.5% CPU · 112.5 µs CPU/req)</sub> | **1.19×** | **0.73×** |

**macOS** (`macos-15`, Apple Silicon)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http3-cleartext | dotnet-httpclient | 🥇 **11,007**<br><sub>(88 MiB / 13.9% CPU · 37.8 µs CPU/req)</sub> | **1.82×** | **1.00×** |
| yarp-reverse-http3-cleartext | dotnet-httpclient | **6,039**<br><sub>(194 MiB / 37.2% CPU · 185.0 µs CPU/req)</sub> | **1.00×** | **0.55×** |
| twp-reverse-http3-cleartext | dotnet-httpclient | **5,785**<br><sub>(134 MiB / 39.0% CPU · 202.0 µs CPU/req)</sub> | **0.96×** | **0.53×** |

## Windows — Titanium vs nginx vs HAProxy vs Envoy vs YARP

Client / origin: HTTP version and whether TLS is used (`plain` = cleartext, `TLS` = encrypted, `QUIC` = HTTP/3).

### Reverse

Median of **3 repeats** on `windows-latest` (4 vCPU / 16 GiB). Bare reverse 5×5 @ `db08dbfe6` — `compare-product` [48015642637](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48015642637). Warmup 2s / measure 8s; concurrency 8, 16, 32, 64. Prefer TWP÷peer ratios over absolute RPS. **RPS cells** include median memory / CPU at the peak-RPS step as `<br><sub>(MiB / CPU%)</sub>` (Linux PSS; macOS and Windows Working Set). nginx terminate peers use `keepalive 256` + streaming buffers. **HAProxy / Envoy are Linux-only peers** (no official Windows port). Cool-paired laptop numbers are for pre-CI validation only and are not published. Product 5×5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) — see [Why this comparison is fair](#user-content-why-this-comparison-is-fair).

**Load generators:** Reverse inbound H3 arms use **`dotnet-httpclient`** (`http_version=3.0`, `RequestVersionExact`). nginx/Windows is same-OS only (no QUIC). HAProxy/Envoy are Linux-only terminate peers.

| Client | Origin | TWP | nginx | YARP |
|---|---|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | 🥇 **30,524**<br><sub>(78 MiB / 46% CPU · 60.3 µs CPU/req)</sub> | **27,264**<br><sub>(128 MiB / 24.8% CPU · 36.4 µs CPU/req)</sub> | **28,120**<br><sub>(93 MiB / 49.9% CPU · 70.9 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/1 · TLS | 🥇 **45,483**<br><sub>(92 MiB / 49.4% CPU · 43.5 µs CPU/req)</sub> | **26,019**<br><sub>(139 MiB / 24.5% CPU · 37.6 µs CPU/req)</sub> | **38,905**<br><sub>(105 MiB / 46.9% CPU · 48.2 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/2 · plain | 🥇 **29,374**<br><sub>(102 MiB / 50.1% CPU · 68.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **25,089**<br><sub>(100 MiB / 52.6% CPU · 83.9 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/2 · TLS | 🥇 **25,234**<br><sub>(113 MiB / 49.4% CPU · 78.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **22,620**<br><sub>(107 MiB / 53.1% CPU · 93.8 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/3 · QUIC | 🥇 **34,138**<br><sub>(119 MiB / 50.2% CPU · 58.9 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **32,206**<br><sub>(129 MiB / 49% CPU · 60.9 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · plain | 🥇 **16,971**<br><sub>(92 MiB / 45.4% CPU · 107.0 µs CPU/req)</sub> | **9,103**<br><sub>(145 MiB / 24.4% CPU · 107.3 µs CPU/req)</sub> | **15,518**<br><sub>(108 MiB / 49.2% CPU · 126.7 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · TLS | 🥇 **25,988**<br><sub>(95 MiB / 48% CPU · 73.9 µs CPU/req)</sub> | **12,781**<br><sub>(147 MiB / 24.5% CPU · 76.8 µs CPU/req)</sub> | **22,031**<br><sub>(110 MiB / 47.2% CPU · 85.7 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/2 · plain | 🥇 **53,114**<br><sub>(129 MiB / 53.5% CPU · 40.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **49,967**<br><sub>(117 MiB / 56.8% CPU · 45.5 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/2 · TLS | 🥇 **20,722**<br><sub>(118 MiB / 48% CPU · 92.6 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **19,392**<br><sub>(119 MiB / 50.9% CPU · 104.9 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/3 · QUIC | 🥇 **16,729**<br><sub>(110 MiB / 49.5% CPU · 118.3 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **15,459**<br><sub>(129 MiB / 50.8% CPU · 131.4 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | **40,526**<br><sub>(121 MiB / 48.4% CPU · 47.8 µs CPU/req)</sub> | **19,222**<br><sub>(129 MiB / 24.8% CPU · 51.6 µs CPU/req)</sub> | 🥇 **41,377**<br><sub>(100 MiB / 50.3% CPU · 48.7 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · TLS | 🥇 **31,088**<br><sub>(126 MiB / 49.1% CPU · 63.2 µs CPU/req)</sub> | **13,201**<br><sub>(140 MiB / 24.7% CPU · 74.7 µs CPU/req)</sub> | **29,974**<br><sub>(113 MiB / 51.1% CPU · 68.2 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/2 · plain | 🥇 **77,780**<br><sub>(102 MiB / 37.8% CPU · 19.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **60,530**<br><sub>(104 MiB / 51.3% CPU · 33.9 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/2 · TLS | 🥇 **98,525**<br><sub>(112 MiB / 38.8% CPU · 15.8 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **79,772**<br><sub>(113 MiB / 50% CPU · 25.1 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/3 · QUIC | 🥇 **24,340**<br><sub>(140 MiB / 47.4% CPU · 78.0 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **24,300**<br><sub>(125 MiB / 50.1% CPU · 82.5 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | **37,966**<br><sub>(115 MiB / 49.3% CPU · 52.0 µs CPU/req)</sub> | **16,561**<br><sub>(145 MiB / 24.6% CPU · 59.4 µs CPU/req)</sub> | 🥇 **38,104**<br><sub>(111 MiB / 51.8% CPU · 54.4 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · TLS | 🥇 **27,497**<br><sub>(135 MiB / 49.3% CPU · 71.7 µs CPU/req)</sub> | **9,985**<br><sub>(147 MiB / 24.6% CPU · 98.4 µs CPU/req)</sub> | **26,978**<br><sub>(111 MiB / 49.1% CPU · 72.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | 🥇 **64,229**<br><sub>(112 MiB / 36% CPU · 22.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **49,619**<br><sub>(118 MiB / 51.9% CPU · 41.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **63,608**<br><sub>(127 MiB / 37.4% CPU · 23.5 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **49,907**<br><sub>(115 MiB / 48.4% CPU · 38.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/3 · QUIC | 🥇 **32,355**<br><sub>(163 MiB / 51.9% CPU · 64.2 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **31,878**<br><sub>(141 MiB / 47.9% CPU · 60.0 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **7,765**<br><sub>(111 MiB / 47.6% CPU · 245.1 µs CPU/req)</sub> | *Not possible (no QUIC)* | **6,974**<br><sub>(157 MiB / 51.6% CPU · 296.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **9,141**<br><sub>(121 MiB / 44.7% CPU · 195.7 µs CPU/req)</sub> | *Not possible (no QUIC)* | **8,740**<br><sub>(167 MiB / 51.3% CPU · 234.9 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · plain | **24,901**<br><sub>(133 MiB / 47.7% CPU · 76.6 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **28,146**<br><sub>(179 MiB / 50.9% CPU · 72.4 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **23,744**<br><sub>(135 MiB / 48.2% CPU · 81.1 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **21,840**<br><sub>(178 MiB / 49.3% CPU · 90.3 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/3 · QUIC | 🥇 **7,654**<br><sub>(109 MiB / 46.7% CPU · 243.9 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **6,648**<br><sub>(164 MiB / 51.2% CPU · 308.2 µs CPU/req)</sub> |

## Linux — Titanium vs nginx vs HAProxy vs Envoy vs YARP

### Reverse

Median of **3 repeats** on `ubuntu-26.04` (4 vCPU / 16 GiB). Bare reverse 5×5 @ `db08dbfe6` — `compare-product` [48015642637](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48015642637). Warmup 2s / measure 8s; concurrency 8, 16, 32, 64. **Linux nginx is the authoritative nginx baseline.** HAProxy (3.2 `USE_QUIC`) and Envoy (GitHub release, HTTP/3 compiled in) run on the same loopback shape as nginx/YARP. nginx terminate peers use `keepalive 256` + streaming buffers. The RPS workflow installs nginx.org mainline (`http_v3_module`), a QUIC-enabled HAProxy, Envoy, and `libmsquic`. Prefer ratios over absolute RPS. Product 5×5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) — see [Why this comparison is fair](#user-content-why-this-comparison-is-fair).

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | **38,411**<br><sub>(61 MiB / 41.2% CPU · 42.9 µs CPU/req)</sub> | 🥇 **57,265**<br><sub>(32 MiB / 36.8% CPU · 25.7 µs CPU/req)</sub> | **50,424**<br><sub>(35 MiB / 41.7% CPU · 33.1 µs CPU/req)</sub> | **26,340**<br><sub>(79 MiB / 61.5% CPU · 93.4 µs CPU/req)</sub> | **35,414**<br><sub>(76 MiB / 44.4% CPU · 50.2 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/1 · TLS | **24,677**<br><sub>(69 MiB / 44.3% CPU · 71.8 µs CPU/req)</sub> | 🥇 **30,270**<br><sub>(39 MiB / 41.4% CPU · 54.6 µs CPU/req)</sub> | **28,856**<br><sub>(39 MiB / 44.6% CPU · 61.9 µs CPU/req)</sub> | **16,847**<br><sub>(81 MiB / 60% CPU · 142.6 µs CPU/req)</sub> | **21,242**<br><sub>(97 MiB / 47.4% CPU · 89.2 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/2 · plain | 🥇 **38,915**<br><sub>(86 MiB / 41.4% CPU · 42.5 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **24,726**<br><sub>(35 MiB / 41.5% CPU · 67.2 µs CPU/req)</sub> | **21,951**<br><sub>(79 MiB / 64.8% CPU · 118.0 µs CPU/req)</sub> | **34,364**<br><sub>(88 MiB / 44.7% CPU · 52.1 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/2 · TLS | 🥇 **33,127**<br><sub>(114 MiB / 40.1% CPU · 48.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **28,459**<br><sub>(37 MiB / 47.7% CPU · 67.1 µs CPU/req)</sub> | **19,504**<br><sub>(80 MiB / 63.7% CPU · 130.6 µs CPU/req)</sub> | **29,974**<br><sub>(83 MiB / 43.4% CPU · 57.9 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/3 · QUIC | **22,415**<br><sub>(97 MiB / 42.3% CPU · 75.5 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **11,433**<br><sub>(83 MiB / 56.7% CPU · 198.5 µs CPU/req)</sub> | 🥇 **22,554**<br><sub>(107 MiB / 42.8% CPU · 75.9 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · plain | **50,027**<br><sub>(73 MiB / 40.1% CPU · 32.1 µs CPU/req)</sub> | 🥇 **71,369**<br><sub>(42 MiB / 34.9% CPU · 19.5 µs CPU/req)</sub> | **67,594**<br><sub>(48 MiB / 40.1% CPU · 23.7 µs CPU/req)</sub> | **40,175**<br><sub>(85 MiB / 54.5% CPU · 54.3 µs CPU/req)</sub> | **43,384**<br><sub>(93 MiB / 44% CPU · 40.5 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · TLS | **45,126**<br><sub>(78 MiB / 39.7% CPU · 35.2 µs CPU/req)</sub> | 🥇 **60,714**<br><sub>(47 MiB / 35.4% CPU · 23.3 µs CPU/req)</sub> | **56,106**<br><sub>(50 MiB / 38.4% CPU · 27.4 µs CPU/req)</sub> | **37,534**<br><sub>(85 MiB / 52.9% CPU · 56.4 µs CPU/req)</sub> | **39,369**<br><sub>(97 MiB / 43.4% CPU · 44.1 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/2 · plain | 🥇 **42,824**<br><sub>(105 MiB / 41.3% CPU · 38.5 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **31,601**<br><sub>(49 MiB / 41.8% CPU · 52.9 µs CPU/req)</sub> | **31,030**<br><sub>(84 MiB / 59.5% CPU · 76.7 µs CPU/req)</sub> | **38,609**<br><sub>(103 MiB / 43.6% CPU · 45.2 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/2 · TLS | **49,586**<br><sub>(127 MiB / 36.4% CPU · 29.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **50,268**<br><sub>(49 MiB / 44.1% CPU · 35.1 µs CPU/req)</sub> | **46,011**<br><sub>(85 MiB / 50.5% CPU · 43.9 µs CPU/req)</sub> | **46,302**<br><sub>(102 MiB / 39% CPU · 33.7 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/3 · QUIC | 🥇 **20,797**<br><sub>(105 MiB / 44.3% CPU · 85.2 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **11,796**<br><sub>(87 MiB / 55.6% CPU · 188.7 µs CPU/req)</sub> | **19,896**<br><sub>(121 MiB / 44.7% CPU · 89.9 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | **30,706**<br><sub>(106 MiB / 44.5% CPU · 58.0 µs CPU/req)</sub> | **29,363**<br><sub>(34 MiB / 45.2% CPU · 61.6 µs CPU/req)</sub> | 🥇 **36,269**<br><sub>(35 MiB / 44.6% CPU · 49.2 µs CPU/req)</sub> | **20,141**<br><sub>(80 MiB / 64.5% CPU · 128.2 µs CPU/req)</sub> | **29,895**<br><sub>(83 MiB / 45.9% CPU · 61.4 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · TLS | **31,185**<br><sub>(115 MiB / 44.4% CPU · 56.9 µs CPU/req)</sub> | **34,450**<br><sub>(43 MiB / 40.6% CPU · 47.1 µs CPU/req)</sub> | 🥇 **38,129**<br><sub>(40 MiB / 38.7% CPU · 40.6 µs CPU/req)</sub> | **22,686**<br><sub>(81 MiB / 57.8% CPU · 101.8 µs CPU/req)</sub> | **29,368**<br><sub>(97 MiB / 43.9% CPU · 59.8 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/2 · plain | 🥇 **58,668**<br><sub>(106 MiB / 31.3% CPU · 21.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **37,718**<br><sub>(35 MiB / 45.1% CPU · 47.8 µs CPU/req)</sub> | **25,115**<br><sub>(79 MiB / 64.7% CPU · 103.0 µs CPU/req)</sub> | **42,694**<br><sub>(94 MiB / 43% CPU · 40.3 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/2 · TLS | 🥇 **83,706**<br><sub>(118 MiB / 29.7% CPU · 14.2 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **56,720**<br><sub>(37 MiB / 43.2% CPU · 30.5 µs CPU/req)</sub> | **59,636**<br><sub>(80 MiB / 50% CPU · 33.6 µs CPU/req)</sub> | **65,583**<br><sub>(92 MiB / 37.1% CPU · 22.6 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/3 · QUIC | 🥇 **33,719**<br><sub>(136 MiB / 41% CPU · 48.6 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **14,932**<br><sub>(82 MiB / 58.4% CPU · 156.4 µs CPU/req)</sub> | **32,123**<br><sub>(117 MiB / 40.8% CPU · 50.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | **34,564**<br><sub>(129 MiB / 43.7% CPU · 50.6 µs CPU/req)</sub> | **41,251**<br><sub>(41 MiB / 36% CPU · 34.9 µs CPU/req)</sub> | 🥇 **44,238**<br><sub>(47 MiB / 38.8% CPU · 35.0 µs CPU/req)</sub> | **28,380**<br><sub>(85 MiB / 55.2% CPU · 77.9 µs CPU/req)</sub> | **31,682**<br><sub>(94 MiB / 43.4% CPU · 54.7 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · TLS | **22,469**<br><sub>(117 MiB / 44.8% CPU · 79.8 µs CPU/req)</sub> | **22,322**<br><sub>(48 MiB / 42.9% CPU · 76.9 µs CPU/req)</sub> | 🥇 **25,240**<br><sub>(48 MiB / 43.9% CPU · 69.5 µs CPU/req)</sub> | **17,040**<br><sub>(85 MiB / 59.6% CPU · 139.8 µs CPU/req)</sub> | **20,733**<br><sub>(103 MiB / 46.6% CPU · 89.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | 🥇 **49,600**<br><sub>(120 MiB / 32.8% CPU · 26.5 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **29,495**<br><sub>(46 MiB / 46.7% CPU · 63.3 µs CPU/req)</sub> | **22,660**<br><sub>(84 MiB / 63.2% CPU · 111.5 µs CPU/req)</sub> | **36,131**<br><sub>(97 MiB / 43% CPU · 47.6 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **55,648**<br><sub>(135 MiB / 32.2% CPU · 23.1 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **39,562**<br><sub>(47 MiB / 44.3% CPU · 44.8 µs CPU/req)</sub> | **33,174**<br><sub>(84 MiB / 54.7% CPU · 65.9 µs CPU/req)</sub> | **41,146**<br><sub>(98 MiB / 40.7% CPU · 39.6 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/3 · QUIC | 🥇 **37,835**<br><sub>(159 MiB / 40.4% CPU · 42.8 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **23,661**<br><sub>(86 MiB / 49.3% CPU · 83.3 µs CPU/req)</sub> | **34,441**<br><sub>(131 MiB / 40.1% CPU · 46.6 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | **22,458**<br><sub>(110 MiB / 46.2% CPU · 82.2 µs CPU/req)</sub> | **0**<br><sub>(peak 20,570 · 44 MiB / 30.8% CPU)</sub> | 🥇 **36,392**<br><sub>(51 MiB / 34.2% CPU · 37.6 µs CPU/req)</sub> | **13,213**<br><sub>(90 MiB / 57.9% CPU · 175.1 µs CPU/req)</sub> | **20,471**<br><sub>(155 MiB / 48.5% CPU · 94.7 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | **23,360**<br><sub>(124 MiB / 45% CPU · 77.0 µs CPU/req)</sub> | **37,000**<br><sub>(53 MiB / 26.3% CPU · 28.4 µs CPU/req)</sub> | 🥇 **37,616**<br><sub>(53 MiB / 30.6% CPU · 32.5 µs CPU/req)</sub> | **17,195**<br><sub>(91 MiB / 52% CPU · 121.0 µs CPU/req)</sub> | **20,155**<br><sub>(168 MiB / 47.9% CPU · 95.0 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · plain | **27,653**<br><sub>(119 MiB / 44.9% CPU · 64.9 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **34,906**<br><sub>(52 MiB / 34.4% CPU · 39.4 µs CPU/req)</sub> | **16,017**<br><sub>(90 MiB / 59.1% CPU · 147.7 µs CPU/req)</sub> | **24,772**<br><sub>(163 MiB / 46.9% CPU · 75.7 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | **19,110**<br><sub>(109 MiB / 46.3% CPU · 97.0 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **22,507**<br><sub>(52 MiB / 36.6% CPU · 65.0 µs CPU/req)</sub> | **9,063**<br><sub>(89 MiB / 60.9% CPU · 268.9 µs CPU/req)</sub> | **16,584**<br><sub>(156 MiB / 47.7% CPU · 115.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/3 · QUIC | 🥇 **25,921**<br><sub>(127 MiB / 39% CPU · 60.2 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **15,677**<br><sub>(90 MiB / 46.9% CPU · 119.7 µs CPU/req)</sub> | **22,774**<br><sub>(178 MiB / 40.7% CPU · 71.5 µs CPU/req)</sub> |

### MITM (TWP only)

Same Client×Origin wires with interception on (`compare-product` [48015642637](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48015642637)). **Lite** = no-op handlers (unchanged-lite finish). **Full** = append-only header mutation (harness: one probe header each way; product: generic append-only relay via `MitmCompressedRelayHelper`). nginx/HAProxy/Envoy/YARP cannot MITM. **Lite÷Reverse** / **Full÷Reverse** vs bare reverse (**same job / comparison-group shard**). Completion gate: Lite ≥ **0.25×** and Full ≥ **0.25×** reverse sustain @ c=64 (median of 3 GHA runs); reverse TWP ÷ closest peer ≥ **0.40×**.

**v1 append-only relay (2026-08-27):** Pre-fix H2→H2 Full÷Reverse was **0.13–0.16×** ([32960766249](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32960766249)). Post-fix @ `df172718`: H2 plain→H2 plain Full **0.77–0.79×**, H3→H1 Full **0.91–0.93×**, all MITM arms ≥ **0.70×** on median of [33041445371](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33041445371), [33055267086](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33055267086), [33055272140](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33055272140).

**v2 drop-only + non-unique append (2026-08-27):** `MitmStaticRebuildHelper` rebuilds static HPACK/QPACK after 1–4 unique header drops; trailing non-unique appends stay on compressed relay. @ `41f4adee`: all MITM arms ≥ **0.70×** on GHA median ([33087088466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466), [33087091622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622), [33105885748](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33105885748) Linux; [33087085235](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087085235), [33087088466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466), [33087091622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622) Windows). H2 plain→H2 plain Full **0.77–0.79×** (Win) / **0.78×** (Lin).

| Client | Origin | Lite sustain | Full sustain | Lite÷Reverse | Full÷Reverse |
|---|---|---:|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | **39,019**<br><sub>(64 MiB / 42.4% CPU · 43.4 µs CPU/req)</sub> | **38,342**<br><sub>(65 MiB / 41.4% CPU · 43.2 µs CPU/req)</sub> | **1.02×** | **1×** |
| HTTP/1 · plain | HTTP/1 · TLS | **24,151**<br><sub>(79 MiB / 45.2% CPU · 74.9 µs CPU/req)</sub> | **23,655**<br><sub>(79 MiB / 44.7% CPU · 75.5 µs CPU/req)</sub> | **0.98×** | **0.96×** |
| HTTP/1 · plain | HTTP/2 · plain | **36,958**<br><sub>(83 MiB / 43.1% CPU · 46.7 µs CPU/req)</sub> | **34,723**<br><sub>(90 MiB / 41.8% CPU · 48.1 µs CPU/req)</sub> | **0.95×** | **0.89×** |
| HTTP/1 · plain | HTTP/2 · TLS | **32,236**<br><sub>(116 MiB / 41.6% CPU · 51.6 µs CPU/req)</sub> | **31,288**<br><sub>(118 MiB / 41.5% CPU · 53.1 µs CPU/req)</sub> | **0.97×** | **0.94×** |
| HTTP/1 · plain | HTTP/3 · QUIC | **22,887**<br><sub>(93 MiB / 43.2% CPU · 75.6 µs CPU/req)</sub> | **22,733**<br><sub>(94 MiB / 43.3% CPU · 76.2 µs CPU/req)</sub> | **1.02×** | **1.01×** |
| HTTP/1 · TLS | HTTP/1 · plain | **49,558**<br><sub>(80 MiB / 40.7% CPU · 32.9 µs CPU/req)</sub> | **47,895**<br><sub>(84 MiB / 40.7% CPU · 34.0 µs CPU/req)</sub> | **0.99×** | **0.96×** |
| HTTP/1 · TLS | HTTP/1 · TLS | **44,880**<br><sub>(91 MiB / 40.2% CPU · 35.9 µs CPU/req)</sub> | **44,290**<br><sub>(90 MiB / 40.3% CPU · 36.4 µs CPU/req)</sub> | **0.99×** | **0.98×** |
| HTTP/1 · TLS | HTTP/2 · plain | **41,212**<br><sub>(113 MiB / 41.8% CPU · 40.6 µs CPU/req)</sub> | **40,729**<br><sub>(108 MiB / 42.2% CPU · 41.5 µs CPU/req)</sub> | **0.96×** | **0.95×** |
| HTTP/1 · TLS | HTTP/2 · TLS | **47,824**<br><sub>(135 MiB / 39.4% CPU · 33.0 µs CPU/req)</sub> | **47,186**<br><sub>(134 MiB / 38.9% CPU · 33.0 µs CPU/req)</sub> | **0.96×** | **0.95×** |
| HTTP/1 · TLS | HTTP/3 · QUIC | **19,924**<br><sub>(107 MiB / 44.2% CPU · 88.8 µs CPU/req)</sub> | **19,623**<br><sub>(109 MiB / 44.5% CPU · 90.7 µs CPU/req)</sub> | **0.96×** | **0.94×** |
| HTTP/2 · plain | HTTP/1 · plain | **30,098**<br><sub>(114 MiB / 45.9% CPU · 60.9 µs CPU/req)</sub> | **29,436**<br><sub>(114 MiB / 45.9% CPU · 62.4 µs CPU/req)</sub> | **0.98×** | **0.96×** |
| HTTP/2 · plain | HTTP/1 · TLS | **29,400**<br><sub>(136 MiB / 43.6% CPU · 59.4 µs CPU/req)</sub> | **29,065**<br><sub>(135 MiB / 44.5% CPU · 61.2 µs CPU/req)</sub> | **0.94×** | **0.93×** |
| HTTP/2 · plain | HTTP/2 · plain | **51,116**<br><sub>(96 MiB / 35.7% CPU · 27.9 µs CPU/req)</sub> | **48,448**<br><sub>(108 MiB / 35.4% CPU · 29.2 µs CPU/req)</sub> | **0.87×** | **0.83×** |
| HTTP/2 · plain | HTTP/2 · TLS | **75,500**<br><sub>(121 MiB / 33.2% CPU · 17.6 µs CPU/req)</sub> | **74,654**<br><sub>(126 MiB / 33.6% CPU · 18.0 µs CPU/req)</sub> | **0.9×** | **0.89×** |
| HTTP/2 · plain | HTTP/3 · QUIC | **33,002**<br><sub>(131 MiB / 41.5% CPU · 50.3 µs CPU/req)</sub> | **32,880**<br><sub>(132 MiB / 41.6% CPU · 50.6 µs CPU/req)</sub> | **0.98×** | **0.98×** |
| HTTP/2 · TLS | HTTP/1 · plain | **35,004**<br><sub>(130 MiB / 44.2% CPU · 50.6 µs CPU/req)</sub> | **34,092**<br><sub>(127 MiB / 44.5% CPU · 52.3 µs CPU/req)</sub> | **1.01×** | **0.99×** |
| HTTP/2 · TLS | HTTP/1 · TLS | **21,913**<br><sub>(139 MiB / 45.8% CPU · 83.6 µs CPU/req)</sub> | **21,463**<br><sub>(115 MiB / 46.2% CPU · 86.0 µs CPU/req)</sub> | **0.98×** | **0.96×** |
| HTTP/2 · TLS | HTTP/2 · plain | **43,547**<br><sub>(125 MiB / 36.6% CPU · 33.6 µs CPU/req)</sub> | **42,048**<br><sub>(124 MiB / 36.5% CPU · 34.7 µs CPU/req)</sub> | **0.88×** | **0.85×** |
| HTTP/2 · TLS | HTTP/2 · TLS | **52,016**<br><sub>(133 MiB / 35.1% CPU · 27.0 µs CPU/req)</sub> | **49,500**<br><sub>(131 MiB / 35.1% CPU · 28.4 µs CPU/req)</sub> | **0.93×** | **0.89×** |
| HTTP/2 · TLS | HTTP/3 · QUIC | **37,304**<br><sub>(160 MiB / 40.3% CPU · 43.2 µs CPU/req)</sub> | **35,970**<br><sub>(156 MiB / 40.3% CPU · 44.8 µs CPU/req)</sub> | **0.99×** | **0.95×** |
| HTTP/3 · QUIC | HTTP/1 · plain | **22,465**<br><sub>(110 MiB / 46.9% CPU · 83.5 µs CPU/req)</sub> | **22,202**<br><sub>(110 MiB / 45.5% CPU · 81.9 µs CPU/req)</sub> | **1×** | **0.99×** |
| HTTP/3 · QUIC | HTTP/1 · TLS | **22,331**<br><sub>(122 MiB / 45.5% CPU · 81.5 µs CPU/req)</sub> | **22,173**<br><sub>(124 MiB / 45.5% CPU · 82.1 µs CPU/req)</sub> | **0.96×** | **0.95×** |
| HTTP/3 · QUIC | HTTP/2 · plain | **27,399**<br><sub>(127 MiB / 44.9% CPU · 65.6 µs CPU/req)</sub> | **27,018**<br><sub>(125 MiB / 45% CPU · 66.6 µs CPU/req)</sub> | **0.99×** | **0.98×** |
| HTTP/3 · QUIC | HTTP/2 · TLS | **18,941**<br><sub>(112 MiB / 45.4% CPU · 96.0 µs CPU/req)</sub> | **18,034**<br><sub>(115 MiB / 45.9% CPU · 101.8 µs CPU/req)</sub> | **0.99×** | **0.94×** |
| HTTP/3 · QUIC | HTTP/3 · QUIC | **24,174**<br><sub>(130 MiB / 41.5% CPU · 68.6 µs CPU/req)</sub> | **25,006**<br><sub>(130 MiB / 42% CPU · 67.2 µs CPU/req)</sub> | **0.93×** | **0.96×** |

## macOS — Titanium vs nginx vs HAProxy vs Envoy vs YARP

### Reverse

Median of **3 repeats** on `macos-15` (Apple Silicon M1, 3-core / 7 GB). Bare reverse 5×5 @ `db08dbfe6` — `compare-product` [48015642637](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48015642637). Warmup 2s / measure 8s; concurrency 8, 16, 32, 64. Prefer TWP÷peer ratios over absolute RPS. **RPS cells** include median memory / CPU at the peak-RPS step as `<br><sub>(MiB / CPU%)</sub>` (Linux PSS; macOS and Windows Working Set). The RPS workflow installs Homebrew nginx (`http_v3_module`), Homebrew HAProxy with `USE_QUIC` (3.2 source fallback), Envoy (Homebrew bottle or pinned darwin-arm64 1.36.7), Homebrew `libmsquic` (+ `DYLD_*`), and YARP. Use the pinned `macos-15` label, not `macos-latest`. Product 5×5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) — see [Why this comparison is fair](#user-content-why-this-comparison-is-fair).

TCP TLS rows are *Not measured* on macOS in this run. .NET 11 cannot complete those wires until [dotnet/runtime#138774](https://github.com/dotnet/runtime/issues/138774) is fixed. Cleartext TCP and HTTP/3 rows were measured.

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | 🥇 **21,058**<br><sub>(113 MiB / 35.3% CPU · 50.3 µs CPU/req)</sub> | **20,936**<br><sub>(69 MiB / 15.1% CPU · 21.7 µs CPU/req)</sub> | **18,853**<br><sub>(121 MiB / 26% CPU · 41.4 µs CPU/req)</sub> | **7,293**<br><sub>(113 MiB / 26.3% CPU · 108.3 µs CPU/req)</sub> | **18,060**<br><sub>(147 MiB / 32.9% CPU · 54.7 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · plain | HTTP/2 · plain | 🥇 **26,940**<br><sub>(129 MiB / 39.3% CPU · 43.8 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **17,045**<br><sub>(124 MiB / 25.3% CPU · 44.5 µs CPU/req)</sub> | **16,343**<br><sub>(111 MiB / 33.5% CPU · 61.6 µs CPU/req)</sub> | **23,690**<br><sub>(150 MiB / 33.5% CPU · 42.5 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · plain | HTTP/3 · QUIC | 🥇 **11,082**<br><sub>(141 MiB / 34.4% CPU · 93.1 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **8,004**<br><sub>(116 MiB / 29.9% CPU · 111.9 µs CPU/req)</sub> | **9,873**<br><sub>(164 MiB / 35.5% CPU · 107.9 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/2 · plain | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/3 · QUIC | *Not measured* | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | *Not measured* | *Not measured* |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **21,164**<br><sub>(173 MiB / 29.5% CPU · 41.9 µs CPU/req)</sub> | **19,160**<br><sub>(70 MiB / 17.7% CPU · 27.7 µs CPU/req)</sub> | **20,965**<br><sub>(135 MiB / 25.9% CPU · 37.0 µs CPU/req)</sub> | **9,886**<br><sub>(113 MiB / 26.1% CPU · 79.3 µs CPU/req)</sub> | **19,689**<br><sub>(150 MiB / 31.4% CPU · 47.9 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · plain | HTTP/2 · plain | **22,767**<br><sub>(165 MiB / 21.4% CPU · 28.2 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **23,071**<br><sub>(176 MiB / 32.1% CPU · 41.7 µs CPU/req)</sub> | **17,204**<br><sub>(111 MiB / 24.2% CPU · 42.2 µs CPU/req)</sub> | 🥇 **30,450**<br><sub>(159 MiB / 35.4% CPU · 34.8 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · plain | HTTP/3 · QUIC | **8,803**<br><sub>(187 MiB / 28% CPU · 95.6 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **8,690**<br><sub>(115 MiB / 25.7% CPU · 88.6 µs CPU/req)</sub> | 🥇 **9,399**<br><sub>(167 MiB / 30.1% CPU · 95.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/3 · QUIC | *Not measured* | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · plain | **6,349**<br><sub>(140 MiB / 31.1% CPU · 147.1 µs CPU/req)</sub> | **0**<br><sub>(peak 3,898 · 89 MiB / 5.5% CPU)</sub> | 🥇 **11,278**<br><sub>(108 MiB / 18.7% CPU · 49.7 µs CPU/req)</sub> | **5,582**<br><sub>(126 MiB / 39.4% CPU · 211.5 µs CPU/req)</sub> | **6,201**<br><sub>(196 MiB / 29% CPU · 140.4 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/2 · plain | **5,036**<br><sub>(143 MiB / 28.8% CPU · 171.8 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **10,034**<br><sub>(110 MiB / 17% CPU · 50.9 µs CPU/req)</sub> | **8,599**<br><sub>(125 MiB / 41.5% CPU · 144.8 µs CPU/req)</sub> | **6,973**<br><sub>(196 MiB / 32.4% CPU · 139.5 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/3 · QUIC | **6,440**<br><sub>(137 MiB / 25.7% CPU · 119.8 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | 🥇 **7,995**<br><sub>(123 MiB / 38.7% CPU · 145.1 µs CPU/req)</sub> | **7,030**<br><sub>(200 MiB / 24.8% CPU · 105.6 µs CPU/req)</sub> |

## Editions (CLI / Plus / Intercept)

**Note:** `twp-reverse-http1` and other library rows use Core with **probe-tuned** settings (no logging, no Via header, probe-warmed certs). Edition rows use `titanium run -c twp.yaml` **product defaults** — prefer the ÷baseline ratio column over absolute RPS. Inspector GUI is not spawnable in the harness; session-path overhead is `twp-cli-intercept-http1` (route `RequestHeaderSet` transform). Pre-origin Plus middleware (CIDR/WAF deny-list/JWT/rate-limit/cache) runs on H1 terminate-lite without `SessionEventArgs`; a cache hit skips the origin. WAF is split into two rows: `twp-cli-plus-waf-http1` is deny-list only (`waf.mode=off`, denyPaths that miss `/`); `twp-cli-plus-waf-screen-http1` turns screening on (`waf.mode=detect`, no denyPaths) so headers/cookies/small bodies force the session path. `twp-cli-extauth-http1` pays one allow subrequest per request. `twp-cli-plugin-dotnet-noop-http1` is route middleware whose .NET `PassthroughPlugin` only calls `next`. JWT caches successful bearer validations. CORS only adds response headers on the way out, so it stays on terminate-lite. Circuit breaker and idempotent retry have to see the request or the status code, so they stay on the session path and should land near the intercept row. Maintainer gate thresholds live under [Maintainer notes](#user-content-maintainer-notes).

Median of **3** repeats on `ubuntu-26.04`. Linux rows in this paste were re-measured @ `db08dbfe6` (Actions [48015652940](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48015652940)). Every edition row in the table was re-measured in that run. Warmup 2s / measure 8s; concurrency 8–64; sustain = median peak RPS among SLO-pass steps @ **c=64**. **RPS cells** show sustain; `<sub>` holds peak (when higher) plus `(MiB / CPU%)`. The Gate column is that script's floor.

| Arm | Linux | Lin÷ | Gate |
|---|---:|---:|---|
| `twp-cli-reverse-http1` vs library | **45,508**<br><sub>(165 MiB / 39.4% CPU · 34.6 µs CPU/req)</sub> | **1.02×** | ≥ **0.50×** |
| `twp-cli-reverse-http1-tls` vs library TLS | **36,378**<br><sub>(125 MiB / 42.5% CPU · 46.7 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-reverse-http1-route` vs CLI | **59,564**<br><sub>(173 MiB / 39.1% CPU · 26.2 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-plus-base-http1` vs CLI | **44,235**<br><sub>(110 MiB / 40.9% CPU · 37.0 µs CPU/req)</sub> | **0.98×** | ≥ **0.50×** |
| `twp-cli-plus-cache-http1` (cold) vs CLI | **33,599**<br><sub>(119 MiB / 44.6% CPU · 53.2 µs CPU/req)</sub> | **0.83×** | ≥ **0.50×** |
| `twp-cli-intercept-http1` vs CLI | **23,570**<br><sub>(119 MiB / 47.6% CPU · 80.8 µs CPU/req)</sub> | **0.75×** | ≥ **0.50×** |
| `twp-cli-plus-waf-http1` vs CLI | **30,094**<br><sub>(170 MiB / 44.1% CPU · 58.6 µs CPU/req)</sub> | **0.97×** | ≥ **0.50×** |
| `twp-cli-plus-waf-screen-http1` vs CLI | **39,632**<br><sub>(179 MiB / 40.4% CPU · 40.8 µs CPU/req)</sub> | **0.85×** | ≥ **0.50×** |
| `twp-cli-plus-cidr-http1` vs CLI | **30,316**<br><sub>(109 MiB / 43.1% CPU · 56.9 µs CPU/req)</sub> | **0.95×** | ≥ **0.50×** |
| `twp-cli-plus-jwt-http1` vs CLI | **31,713**<br><sub>(123 MiB / 42.9% CPU · 54.1 µs CPU/req)</sub> | **0.94×** | ≥ **0.50×** |
| `twp-cli-plus-ratelimit-http1` vs CLI | **42,036**<br><sub>(111 MiB / 41.9% CPU · 39.9 µs CPU/req)</sub> | **0.97×** | ≥ **0.50×** |
| `twp-cli-plus-fleet-ratelimit-http1` vs CLI | **40,130**<br><sub>(115 MiB / 42.1% CPU · 41.9 µs CPU/req)</sub> | **0.95×** | ≥ **0.50×** |
| `twp-cli-plus-manager-agent-http1` vs CLI | **39,739**<br><sub>(113 MiB / 39.4% CPU · 39.6 µs CPU/req)</sub> | **1.01×** | ≥ **0.50×** |
| `twp-cli-plus-resilience-http1` vs CLI | **32,759**<br><sub>(117 MiB / 41.4% CPU · 50.5 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-plus-discovery-file-http1` vs CLI | **42,382**<br><sub>(116 MiB / 41.3% CPU · 39.0 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-plus-metrics-scrape-http1` vs CLI | **31,491**<br><sub>(112 MiB / 43.0% CPU · 54.6 µs CPU/req)</sub> | **0.98×** | ≥ **0.50×** |
| `twp-cli-plus-cache-hit-http1` vs cache cold | **76,055**<br><sub>(117 MiB / 44.7% CPU · 23.5 µs CPU/req)</sub> | **2.26×** | ≥ **0.50×** |
| `twp-cli-plus-cors-http1` vs CLI | **39,807**<br><sub>(110 MiB / 41.5% CPU · 41.7 µs CPU/req)</sub> | **0.94×** | ≥ **0.50×** |
| `twp-cli-plus-circuit-http1` vs CLI | **25,030**<br><sub>(116 MiB / 46.0% CPU · 73.4 µs CPU/req)</sub> | **0.79×** | ≥ **0.50×** |
| `twp-cli-plus-retry-http1` vs CLI | **40,871**<br><sub>(115 MiB / 39.6% CPU · 38.7 µs CPU/req)</sub> | **0.85×** | ≥ **0.50×** |
| `twp-cli-extauth-http1` vs CLI | **21,073**<br><sub>(121 MiB / 43.6% CPU · 82.8 µs CPU/req)</sub> | **0.52×** | ≥ **0.50×** |
| `twp-cli-static-http1` vs CLI | **81,083**<br><sub>(103 MiB / 44.0% CPU · 21.7 µs CPU/req)</sub> | **1.87×** | ≥ **0.50×** |
| `twp-cli-logging-http1` vs CLI | **31,284**<br><sub>(102 MiB / 42.6% CPU · 54.5 µs CPU/req)</sub> | **1.01×** | ≥ **0.50×** |
| `twp-cli-lb-leasttime-http1` vs route | **29,768**<br><sub>(130 MiB / 65.4% CPU · 87.9 µs CPU/req)</sub> | **0.94×** | ≥ **0.50×** |
| `twp-cli-dialect-twp-http1` vs CLI | **49,238**<br><sub>(101 MiB / 37.8% CPU · 30.7 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-script-lua-noop-http1` vs route | **39,657**<br><sub>(191 MiB / 50.9% CPU · 51.4 µs CPU/req)</sub> | **0.66×** | ≥ **0.50×** |
| `twp-cli-script-lua-header-http1` vs route | **32,621**<br><sub>(123 MiB / 45.0% CPU · 55.1 µs CPU/req)</sub> | **0.69×** | ≥ **0.50×** |
| `twp-cli-script-wasm-noop-http1` vs route | **22,649**<br><sub>(128 MiB / 50.1% CPU · 88.4 µs CPU/req)</sub> | **0.70×** | ≥ **0.50×** |
| `twp-cli-script-lua-slow-upstream-http1` vs slow upstream | **3,096**<br><sub>(142 MiB / 12.0% CPU · 155.2 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-script-1in50-http1` vs route | **49,234**<br><sub>(184 MiB / 42.9% CPU · 34.9 µs CPU/req)</sub> | **0.81×** | ≥ **0.50×** |
| `twp-cli-plugin-dotnet-noop-http1` vs route | **33,134**<br><sub>(120 MiB / 45.1% CPU · 54.4 µs CPU/req)</sub> | **0.78×** | ≥ **0.50×** |
| `twp-cli-geo-http1` vs route | **31,165**<br><sub>(108 MiB / 42.6% CPU · 54.7 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-compress-h2-h2` vs route | **30,667**<br><sub>(108 MiB / 42.5% CPU · 55.5 µs CPU/req)</sub> | **1.01×** | ≥ **0.50×** |
| `twp-cli-compress-h3` vs route | **31,952**<br><sub>(108 MiB / 42.8% CPU · 53.6 µs CPU/req)</sub> | **1.01×** | ≥ **0.50×** |
| `twp-cli-health-grpc-http1` vs route | **31,157**<br><sub>(108 MiB / 42.0% CPU · 53.9 µs CPU/req)</sub> | **0.98×** | ≥ **0.50×** |
| `twp-cli-zoneaware-http1` vs route | **45,667**<br><sub>(108 MiB / 36.0% CPU · 31.6 µs CPU/req)</sub> | **0.95×** | ≥ **0.50×** |
| `twp-cli-tcp-tlsterm` vs route | **50,738**<br><sub>(108 MiB / 38.8% CPU · 30.5 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-ws-h3` vs route | **31,110**<br><sub>(108 MiB / 43.0% CPU · 55.2 µs CPU/req)</sub> | **1.01×** | ≥ **0.50×** |
| `twp-cli-compress-zstd-http1` vs route | **59,331**<br><sub>(173 MiB / 39.0% CPU · 26.3 µs CPU/req)</sub> | **1.01×** | ≥ **0.50×** |
| `twp-cli-overload-http1` vs route | **49,331**<br><sub>(107 MiB / 39.5% CPU · 32.0 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-hotrestart-http1` vs route | **32,064**<br><sub>(108 MiB / 42.7% CPU · 53.2 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |

`validate-edition-gates.ps1` floors are **0.50×**. Each ÷ column uses the two arms from the same job. Circuit breaker and idempotent retry stay on the session path, so a ratio near intercept is expected. Local smoke ratios are pre-CI validation only and are not published.

## Heavier reverse workloads

Same runners and harness as the tiny-GET tables, but with larger bodies, POST, lossy links, TLS cost, and architecture-sensitive paths (slow consumer / early response / duplex). **PUT with the same body is the same proxy work as POST; DELETE with no body matches GET** — only POST is published. Bodies/POST/lossy stay **half-duplex**. Local cool-paired numbers are for pre-CI validation and are not published. How maintainers refresh these tables (modes, shards, paste scripts) is under [Maintainer notes](#user-content-maintainer-notes). **Larger-body check:** 64 / 256 KiB H2 TLS→H2 TLS is where body copy dominates headers — ratios vs YARP are in the tables below (@ `db08dbfe6`), unlike the tiny-GET H2↔H2 medals above. Those cells also show goodput (MiB/s) and µs CPU/req, and the medal on those rows follows goodput.

Lossy link = **userspace** delay/drop shim (not kernel `netem`): TCP gets per-buffer delay + occasional whole-connection stalls (honest head-of-line for multiplexed HTTP/2); UDP is **loss% only** (no per-datagram delay) + drops (QUIC / MsQuic-safe). Lossy tables publish HTTP/1, HTTP/2, and HTTP/3.

### Windows — heavier reverse GET (64 KiB / 256 KiB)

Median of **3** repeats on `windows-latest` @ `db08dbfe6`. Source: Actions [48027244876](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027244876) (`compare-bodies`). Warmup 2s / measure 8s. **RPS cells** include `(MiB / CPU%)` footprints.

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).


























| Body | Client | Origin | TWP | nginx | YARP |
|---|---|---|---:|---:|---:|
| 64 KiB | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **8,816**<br><sub>(101 MiB / 44.9% CPU · 551 MiB/s · 203.7 µs CPU/req)</sub> | **674**<br><sub>(144 MiB / 24.8% CPU · 42 MiB/s · 1468.0 µs CPU/req)</sub> | **7,225**<br><sub>(144 MiB / 48.5% CPU · 452 MiB/s · 268.7 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · TLS | HTTP/1 · plain | 🥇 **10,669**<br><sub>(173 MiB / 49.2% CPU · 667 MiB/s · 184.5 µs CPU/req)</sub> | **769**<br><sub>(144 MiB / 24.8% CPU · 48 MiB/s · 1289.0 µs CPU/req)</sub> | **9,658**<br><sub>(127 MiB / 49.2% CPU · 604 MiB/s · 203.6 µs CPU/req)</sub> |
| 64 KiB | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **4,043**<br><sub>(157 MiB / 39.1% CPU · 253 MiB/s · 386.8 µs CPU/req)</sub> | *Not possible (no QUIC)* | **2,469**<br><sub>(193 MiB / 51.9% CPU · 154 MiB/s · 840.5 µs CPU/req)</sub> |
| 256 KiB | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **2,802**<br><sub>(124 MiB / 43.5% CPU · 700 MiB/s · 620.8 µs CPU/req)</sub> | **158**<br><sub>(144 MiB / 24.5% CPU · 40 MiB/s · 6183.2 µs CPU/req)</sub> | **2,521**<br><sub>(142 MiB / 46.5% CPU · 630 MiB/s · 738.4 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/1 · plain | **2,545**<br><sub>(181 MiB / 43.9% CPU · 636 MiB/s · 690.6 µs CPU/req)</sub> | **196**<br><sub>(peak 198 · 145 MiB / 24.6% CPU · 49 MiB/s · 5015.8 µs CPU/req)</sub> | 🥇 **2,646**<br><sub>(133 MiB / 44.2% CPU · 662 MiB/s · 668.1 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **358**<br><sub>(peak 592 · 103 MiB / 35.6% CPU · 90 MiB/s · 3971.0 µs CPU/req)</sub> | *Not possible (no QUIC)* | 🥇 **766**<br><sub>(191 MiB / 52.7% CPU · 191 MiB/s · 2753.9 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · plain | HTTP/1 · plain | 🥇 **24,937**<br><sub>(155 MiB / 39.5% CPU · 1,559 MiB/s · 63.4 µs CPU/req)</sub> | **6,895**<br><sub>(130 MiB / 24.7% CPU · 431 MiB/s · 143.1 µs CPU/req)</sub> | **21,652**<br><sub>(119 MiB / 44.8% CPU · 1,353 MiB/s · 82.8 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **7,435**<br><sub>(164 MiB / 45.1% CPU · 465 MiB/s · 242.5 µs CPU/req)</sub> | *Not possible* | **6,917**<br><sub>(157 MiB / 48.1% CPU · 432 MiB/s · 278.3 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **5,958**<br><sub>(171 MiB / 44.9% CPU · 372 MiB/s · 301.2 µs CPU/req)</sub> | *Not possible* | **5,345**<br><sub>(152 MiB / 47.8% CPU · 334 MiB/s · 357.6 µs CPU/req)</sub> |
| 64 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **3,673**<br><sub>(129 MiB / 42.2% CPU · 230 MiB/s · 460.2 µs CPU/req)</sub> | *Not possible* | **2,026**<br><sub>(201 MiB / 51.5% CPU · 127 MiB/s · 1017.6 µs CPU/req)</sub> |
| 64 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **6,337**<br><sub>(152 MiB / 43.4% CPU · 396 MiB/s · 273.9 µs CPU/req)</sub> | *Not possible (no QUIC)* | **3,816**<br><sub>(189 MiB / 50.8% CPU · 238 MiB/s · 532.1 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · plain | HTTP/1 · plain | 🥇 **3,934**<br><sub>(157 MiB / 34.7% CPU · 984 MiB/s · 353.0 µs CPU/req)</sub> | **784**<br><sub>(130 MiB / 23.7% CPU · 196 MiB/s · 1210.0 µs CPU/req)</sub> | **3,710**<br><sub>(115 MiB / 41.0% CPU · 927 MiB/s · 442.3 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **2,243**<br><sub>(186 MiB / 45.2% CPU · 561 MiB/s · 806.2 µs CPU/req)</sub> | *Not possible* | **2,027**<br><sub>(162 MiB / 45.1% CPU · 507 MiB/s · 890.0 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **2,600**<br><sub>(193 MiB / 39.5% CPU · 650 MiB/s · 608.2 µs CPU/req)</sub> | *Not possible* | **2,424**<br><sub>(169 MiB / 39.5% CPU · 606 MiB/s · 651.6 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | **355**<br><sub>(peak 491 · 110 MiB / 43.0% CPU · 89 MiB/s · 4846.4 µs CPU/req)</sub> | *Not possible* | 🥇 **678**<br><sub>(191 MiB / 52.2% CPU · 170 MiB/s · 3080.2 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | **489**<br><sub>(137 MiB / 45.1% CPU · 122 MiB/s · 3690.9 µs CPU/req)</sub> | *Not possible (no QUIC)* | 🥇 **494**<br><sub>(196 MiB / 49.5% CPU · 123 MiB/s · 4014.6 µs CPU/req)</sub> |

nginx/Windows collapses on large reverse bodies in this harness; treat as same-OS only. Prefer the ratio columns; absolute RPS swings by VM.

### Linux — heavier reverse GET (64 KiB / 256 KiB)

Median of **3** repeats @ `db08dbfe6`. Source: Actions [48027244876](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027244876) (`compare-bodies`). Warmup 2s / measure 8s.


| Body | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| 64 KiB | HTTP/1 · TLS | HTTP/1 · plain | **9,217**<br><sub>(89 MiB / 41.3% CPU · 576 MiB/s · 179.2 µs CPU/req)</sub> | **5,743**<br><sub>(40 MiB / 53.6% CPU · 359 MiB/s · 373.7 µs CPU/req)</sub> | 🥇 **9,420**<br><sub>(52 MiB / 42.2% CPU · 589 MiB/s · 179.0 µs CPU/req)</sub> | **7,593**<br><sub>(91 MiB / 49.2% CPU · 475 MiB/s · 259.0 µs CPU/req)</sub> | **6,693**<br><sub>(123 MiB / 48.4% CPU · 418 MiB/s · 289.0 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · TLS | HTTP/1 · plain | 🥇 **14,504**<br><sub>(167 MiB / 37.5% CPU · 907 MiB/s · 103.6 µs CPU/req)</sub> | **8,783**<br><sub>(41 MiB / 49.5% CPU · 549 MiB/s · 225.4 µs CPU/req)</sub> | **11,757**<br><sub>(53 MiB / 47.3% CPU · 735 MiB/s · 160.9 µs CPU/req)</sub> | **14,497**<br><sub>(92 MiB / 44.1% CPU · 906 MiB/s · 121.7 µs CPU/req)</sub> | **11,978**<br><sub>(109 MiB / 43.4% CPU · 749 MiB/s · 144.9 µs CPU/req)</sub> |
| 64 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **5,701**<br><sub>(150 MiB / 42.5% CPU · 356 MiB/s · 298.2 µs CPU/req)</sub> | **2,708**<br><sub>(53 MiB / 38.4% CPU · 169 MiB/s · 567.3 µs CPU/req)</sub> | 🥇 **5,908**<br><sub>(60 MiB / 41.2% CPU · 369 MiB/s · 279.1 µs CPU/req)</sub> | **4,066**<br><sub>(98 MiB / 52.4% CPU · 254 MiB/s · 515.9 µs CPU/req)</sub> | **3,724**<br><sub>(181 MiB / 52.2% CPU · 233 MiB/s · 560.6 µs CPU/req)</sub> |
| 256 KiB | HTTP/1 · TLS | HTTP/1 · plain | **5,669**<br><sub>(84 MiB / 26.5% CPU · 1,417 MiB/s · 186.8 µs CPU/req)</sub> | **4,106**<br><sub>(41 MiB / 40.9% CPU · 1,027 MiB/s · 398.7 µs CPU/req)</sub> | 🥇 **5,853**<br><sub>(52 MiB / 25.5% CPU · 1,463 MiB/s · 174.1 µs CPU/req)</sub> | **5,134**<br><sub>(103 MiB / 32.1% CPU · 1,284 MiB/s · 250.4 µs CPU/req)</sub> | **4,426**<br><sub>(124 MiB / 40.7% CPU · 1,107 MiB/s · 367.8 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/1 · plain | **3,277**<br><sub>(180 MiB / 33.8% CPU · 819 MiB/s · 412.7 µs CPU/req)</sub> | **2,311**<br><sub>(41 MiB / 50.8% CPU · 578 MiB/s · 878.6 µs CPU/req)</sub> | **3,185**<br><sub>(52 MiB / 39.3% CPU · 796 MiB/s · 493.5 µs CPU/req)</sub> | 🥇 **3,482**<br><sub>(113 MiB / 36.2% CPU · 870 MiB/s · 415.5 µs CPU/req)</sub> | **2,943**<br><sub>(118 MiB / 42.1% CPU · 736 MiB/s · 572.6 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **2,568**<br><sub>(131 MiB / 45.1% CPU · 642 MiB/s · 702.3 µs CPU/req)</sub> | **1,029**<br><sub>(53 MiB / 25.0% CPU · 257 MiB/s · 970.4 µs CPU/req)</sub> | 🥇 **3,050**<br><sub>(60 MiB / 31.7% CPU · 762 MiB/s · 415.9 µs CPU/req)</sub> | **2,456**<br><sub>(114 MiB / 43.5% CPU · 614 MiB/s · 708.6 µs CPU/req)</sub> | **1,764**<br><sub>(194 MiB / 50.9% CPU · 441 MiB/s · 1153.9 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · plain | HTTP/1 · plain | 🥇 **11,937**<br><sub>(144 MiB / 38.2% CPU · 746 MiB/s · 127.9 µs CPU/req)</sub> | **6,705**<br><sub>(34 MiB / 51.7% CPU · 419 MiB/s · 308.2 µs CPU/req)</sub> | **10,446**<br><sub>(42 MiB / 46.6% CPU · 653 MiB/s · 178.6 µs CPU/req)</sub> | **9,171**<br><sub>(87 MiB / 53.4% CPU · 573 MiB/s · 232.7 µs CPU/req)</sub> | **9,823**<br><sub>(108 MiB / 45.2% CPU · 614 MiB/s · 184.1 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **10,851**<br><sub>(172 MiB / 35.1% CPU · 678 MiB/s · 129.2 µs CPU/req)</sub> | *Not possible* | **8,485**<br><sub>(56 MiB / 45.4% CPU · 530 MiB/s · 213.8 µs CPU/req)</sub> | **9,202**<br><sub>(94 MiB / 45.2% CPU · 575 MiB/s · 196.4 µs CPU/req)</sub> | **7,713**<br><sub>(165 MiB / 44.7% CPU · 482 MiB/s · 231.6 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **5,758**<br><sub>(166 MiB / 39.3% CPU · 360 MiB/s · 272.7 µs CPU/req)</sub> | *Not possible* | **4,561**<br><sub>(54 MiB / 47.7% CPU · 285 MiB/s · 418.0 µs CPU/req)</sub> | **5,023**<br><sub>(99 MiB / 45.7% CPU · 314 MiB/s · 364.1 µs CPU/req)</sub> | **4,208**<br><sub>(146 MiB / 44.6% CPU · 263 MiB/s · 424.0 µs CPU/req)</sub> |
| 64 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | **6,971**<br><sub>(143 MiB / 36.2% CPU · 436 MiB/s · 208.0 µs CPU/req)</sub> | *Not possible* | 🥇 **7,461**<br><sub>(63 MiB / 40.1% CPU · 466 MiB/s · 215.2 µs CPU/req)</sub> | **5,315**<br><sub>(104 MiB / 47.5% CPU · 332 MiB/s · 357.6 µs CPU/req)</sub> | **4,596**<br><sub>(217 MiB / 46.9% CPU · 287 MiB/s · 408.4 µs CPU/req)</sub> |
| 64 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | **4,168**<br><sub>(164 MiB / 42.4% CPU · 261 MiB/s · 407.0 µs CPU/req)</sub> | **2,341**<br><sub>(56 MiB / 38.8% CPU · 146 MiB/s · 662.6 µs CPU/req)</sub> | 🥇 **4,185**<br><sub>(60 MiB / 43.1% CPU · 262 MiB/s · 411.5 µs CPU/req)</sub> | **3,267**<br><sub>(98 MiB / 51.5% CPU · 204 MiB/s · 630.8 µs CPU/req)</sub> | **2,815**<br><sub>(197 MiB / 50.4% CPU · 176 MiB/s · 716.6 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · plain | HTTP/1 · plain | **3,852**<br><sub>(169 MiB / 28.5% CPU · 963 MiB/s · 296.2 µs CPU/req)</sub> | **2,674**<br><sub>(34 MiB / 49.0% CPU · 669 MiB/s · 733.1 µs CPU/req)</sub> | **3,971**<br><sub>(42 MiB / 31.2% CPU · 993 MiB/s · 313.9 µs CPU/req)</sub> | 🥇 **4,159**<br><sub>(105 MiB / 32.2% CPU · 1,040 MiB/s · 309.3 µs CPU/req)</sub> | **3,819**<br><sub>(110 MiB / 34.8% CPU · 955 MiB/s · 364.4 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **3,682**<br><sub>(186 MiB / 30.9% CPU · 920 MiB/s · 335.5 µs CPU/req)</sub> | *Not possible* | **3,465**<br><sub>(64 MiB / 36.0% CPU · 866 MiB/s · 416.1 µs CPU/req)</sub> | **3,494**<br><sub>(106 MiB / 32.6% CPU · 874 MiB/s · 372.8 µs CPU/req)</sub> | **2,723**<br><sub>(156 MiB / 35.7% CPU · 681 MiB/s · 524.7 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · TLS | **2,831**<br><sub>(241 MiB / 33.9% CPU · 708 MiB/s · 478.6 µs CPU/req)</sub> | *Not possible* | 🥇 **2,879**<br><sub>(60 MiB / 34.9% CPU · 720 MiB/s · 485.2 µs CPU/req)</sub> | **2,768**<br><sub>(108 MiB / 34.7% CPU · 692 MiB/s · 501.7 µs CPU/req)</sub> | **2,157**<br><sub>(144 MiB / 39.5% CPU · 539 MiB/s · 731.8 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | **1,084**<br><sub>(125 MiB / 41.2% CPU · 271 MiB/s · 1519.7 µs CPU/req)</sub> | *Not possible* | 🥇 **1,316**<br><sub>(71 MiB / 35.8% CPU · 329 MiB/s · 1088.0 µs CPU/req)</sub> | **1,032**<br><sub>(113 MiB / 44.9% CPU · 258 MiB/s · 1741.0 µs CPU/req)</sub> | **833**<br><sub>(194 MiB / 46.5% CPU · 208 MiB/s · 2231.5 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | **1,842**<br><sub>(161 MiB / 40.2% CPU · 460 MiB/s · 872.2 µs CPU/req)</sub> | **960**<br><sub>(58 MiB / 36.1% CPU · 240 MiB/s · 1503.4 µs CPU/req)</sub> | 🥇 **1,932**<br><sub>(62 MiB / 37.6% CPU · 483 MiB/s · 778.2 µs CPU/req)</sub> | **1,825**<br><sub>(112 MiB / 43.6% CPU · 456 MiB/s · 954.6 µs CPU/req)</sub> | **1,392**<br><sub>(216 MiB / 46.2% CPU · 348 MiB/s · 1328.3 µs CPU/req)</sub> |

Prefer the ratio columns; absolute RPS swings by VM.

### macOS — heavier reverse GET (64 KiB / 256 KiB)

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `db08dbfe6`. Source: Actions [48027244876](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027244876) (`compare-bodies`). Warmup 2s / measure 8s.

| Body | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| 64 KiB | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **1,212**<br><sub>(165 MiB / 31.1% CPU · 76 MiB/s · 769.5 µs CPU/req)</sub> | 🥇 **1,754**<br><sub>(98 MiB / 24.2% CPU · 110 MiB/s · 413.7 µs CPU/req)</sub> | **1,156**<br><sub>(130 MiB / 27.3% CPU · 72 MiB/s · 709.5 µs CPU/req)</sub> | **1,155**<br><sub>(133 MiB / 45.8% CPU · 72 MiB/s · 1189.2 µs CPU/req)</sub> | **800**<br><sub>(228 MiB / 39.4% CPU · 50 MiB/s · 1476.4 µs CPU/req)</sub> |
| 256 KiB | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **444**<br><sub>(153 MiB / 37.4% CPU · 111 MiB/s · 2525.9 µs CPU/req)</sub> | 🥇 **736**<br><sub>(98 MiB / 26.0% CPU · 184 MiB/s · 1060.8 µs CPU/req)</sub> | **371**<br><sub>(105 MiB / 25.6% CPU · 93 MiB/s · 2067.6 µs CPU/req)</sub> | **451**<br><sub>(148 MiB / 46.8% CPU · 113 MiB/s · 3114.4 µs CPU/req)</sub> | **306**<br><sub>(231 MiB / 37.8% CPU · 77 MiB/s · 3699.1 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · plain | HTTP/1 · plain | **10,289**<br><sub>(226 MiB / 32.2% CPU · 643 MiB/s · 93.9 µs CPU/req)</sub> | 🥇 **11,236**<br><sub>(74 MiB / 18.6% CPU · 702 MiB/s · 49.7 µs CPU/req)</sub> | **10,626**<br><sub>(107 MiB / 24.5% CPU · 664 MiB/s · 69.2 µs CPU/req)</sub> | **9,079**<br><sub>(132 MiB / 27.1% CPU · 567 MiB/s · 89.6 µs CPU/req)</sub> | **9,355**<br><sub>(169 MiB / 34.5% CPU · 585 MiB/s · 110.5 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/2 · plain | HTTP/1 · plain | **2,770**<br><sub>(238 MiB / 21.8% CPU · 693 MiB/s · 236.4 µs CPU/req)</sub> | **3,396**<br><sub>(74 MiB / 15.9% CPU · 849 MiB/s · 140.4 µs CPU/req)</sub> | **3,882**<br><sub>(103 MiB / 23.6% CPU · 970 MiB/s · 182.4 µs CPU/req)</sub> | 🥇 **4,119**<br><sub>(145 MiB / 25.4% CPU · 1,030 MiB/s · 185.0 µs CPU/req)</sub> | **3,657**<br><sub>(172 MiB / 33.7% CPU · 914 MiB/s · 276.6 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

### Windows — POST 64 KiB request + 64 KiB response

Median of **3** repeats on `windows-latest` @ `db08dbfe6`. Source: Actions [48027250896](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027250896) (`compare-post`).

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).


























| Client | Origin | TWP | nginx | YARP |
|---|---|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | 🥇 **11,781**<br><sub>(103 MiB / 40.0% CPU · 1,473 MiB/s · 135.7 µs CPU/req)</sub> | **662**<br><sub>(145 MiB / 24.8% CPU · 83 MiB/s · 1500.2 µs CPU/req)</sub> | **7,836**<br><sub>(135 MiB / 51.2% CPU · 980 MiB/s · 261.5 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | 🥇 **5,316**<br><sub>(204 MiB / 47.9% CPU · 665 MiB/s · 360.5 µs CPU/req)</sub> | **483**<br><sub>(149 MiB / 24.9% CPU · 60 MiB/s · 2059.2 µs CPU/req)</sub> | **4,916**<br><sub>(132 MiB / 48.7% CPU · 614 MiB/s · 396.6 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **2,958**<br><sub>(168 MiB / 46.3% CPU · 370 MiB/s · 626.7 µs CPU/req)</sub> | *Not possible (no QUIC)* | **2,136**<br><sub>(209 MiB / 53.7% CPU · 267 MiB/s · 1005.1 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **6,695**<br><sub>(201 MiB / 41.1% CPU · 837 MiB/s · 245.9 µs CPU/req)</sub> | **3,597**<br><sub>(133 MiB / 24.4% CPU · 450 MiB/s · 271.9 µs CPU/req)</sub> | **6,298**<br><sub>(115 MiB / 46.9% CPU · 787 MiB/s · 297.7 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | 🥇 **4,051**<br><sub>(168 MiB / 40.2% CPU · 506 MiB/s · 396.7 µs CPU/req)</sub> | *Not possible* | **3,199**<br><sub>(155 MiB / 47.2% CPU · 400 MiB/s · 590.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **3,118**<br><sub>(168 MiB / 42.3% CPU · 390 MiB/s · 542.9 µs CPU/req)</sub> | *Not possible* | **2,413**<br><sub>(161 MiB / 48.0% CPU · 302 MiB/s · 795.8 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **3,498**<br><sub>(194 MiB / 43.1% CPU · 437 MiB/s · 492.3 µs CPU/req)</sub> | *Not possible* | **2,259**<br><sub>(222 MiB / 49.3% CPU · 282 MiB/s · 873.4 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **1,840**<br><sub>(174 MiB / 45.4% CPU · 230 MiB/s · 986.8 µs CPU/req)</sub> | *Not possible (no QUIC)* | **1,262**<br><sub>(206 MiB / 51.6% CPU · 158 MiB/s · 1633.9 µs CPU/req)</sub> |

TWP leads H2→H1 POST (about **1.1–1.3×** YARP) and H3 POST (about **1.0–1.1×** YARP). H2 TLS→H2 TLS POST sustain is about **1.2–1.4×** YARP.

### Linux — POST 64 KiB request + 64 KiB response

Median of **3** repeats @ `db08dbfe6`. Source: Actions [48027250896](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027250896) (`compare-post`).


| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | **11,404**<br><sub>(94 MiB / 37.9% CPU · 1,426 MiB/s · 132.8 µs CPU/req)</sub> | **9,842**<br><sub>(42 MiB / 44.0% CPU · 1,230 MiB/s · 178.7 µs CPU/req)</sub> | 🥇 **11,906**<br><sub>(54 MiB / 40.3% CPU · 1,488 MiB/s · 135.4 µs CPU/req)</sub> | **10,838**<br><sub>(91 MiB / 43.5% CPU · 1,355 MiB/s · 160.4 µs CPU/req)</sub> | **7,423**<br><sub>(130 MiB / 52.8% CPU · 928 MiB/s · 284.6 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | 🥇 **8,009**<br><sub>(183 MiB / 40.1% CPU · 1,001 MiB/s · 200.1 µs CPU/req)</sub> | **7,068**<br><sub>(48 MiB / 46.3% CPU · 884 MiB/s · 262.2 µs CPU/req)</sub> | **7,899**<br><sub>(55 MiB / 44.4% CPU · 987 MiB/s · 225.0 µs CPU/req)</sub> | **7,176**<br><sub>(peak 8,783 · 85 MiB / 36.4% CPU · 897 MiB/s · 203.1 µs CPU/req)</sub> | **6,930**<br><sub>(117 MiB / 45.9% CPU · 866 MiB/s · 264.9 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **4,333**<br><sub>(192 MiB / 44.0% CPU · 542 MiB/s · 405.9 µs CPU/req)</sub> | **1,413**<br><sub>(52 MiB / 47.5% CPU · 177 MiB/s · 1344.7 µs CPU/req)</sub> | **3,972**<br><sub>(59 MiB / 44.2% CPU · 496 MiB/s · 445.1 µs CPU/req)</sub> | **0**<br><sub>(88 MiB / 0.2% CPU)</sub> | **3,143**<br><sub>(212 MiB / 51.1% CPU · 393 MiB/s · 650.4 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | **10,075**<br><sub>(191 MiB / 36.4% CPU · 1,259 MiB/s · 144.3 µs CPU/req)</sub> | **7,725**<br><sub>(41 MiB / 46.5% CPU · 966 MiB/s · 240.8 µs CPU/req)</sub> | 🥇 **10,391**<br><sub>(45 MiB / 40.4% CPU · 1,299 MiB/s · 155.3 µs CPU/req)</sub> | **7,852**<br><sub>(peak 10,259 · 80 MiB / 35.9% CPU · 981 MiB/s · 182.9 µs CPU/req)</sub> | **8,935**<br><sub>(116 MiB / 42.9% CPU · 1,117 MiB/s · 191.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | 🥇 **8,915**<br><sub>(179 MiB / 33.7% CPU · 1,114 MiB/s · 151.0 µs CPU/req)</sub> | *Not possible* | **6,971**<br><sub>(57 MiB / 42.5% CPU · 871 MiB/s · 243.6 µs CPU/req)</sub> | **8,493**<br><sub>(95 MiB / 39.8% CPU · 1,062 MiB/s · 187.6 µs CPU/req)</sub> | **5,237**<br><sub>(146 MiB / 43.4% CPU · 655 MiB/s · 331.6 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **6,727**<br><sub>(178 MiB / 35.2% CPU · 841 MiB/s · 209.6 µs CPU/req)</sub> | *Not possible* | **6,104**<br><sub>(55 MiB / 39.0% CPU · 763 MiB/s · 255.8 µs CPU/req)</sub> | **6,297**<br><sub>(98 MiB / 40.5% CPU · 787 MiB/s · 257.1 µs CPU/req)</sub> | **4,239**<br><sub>(147 MiB / 42.5% CPU · 530 MiB/s · 400.9 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **3,580**<br><sub>(191 MiB / 37.9% CPU · 447 MiB/s · 423.6 µs CPU/req)</sub> | *Not possible* | **3,258**<br><sub>(60 MiB / 44.7% CPU · 407 MiB/s · 549.1 µs CPU/req)</sub> | **0**<br><sub>(88 MiB / 0.1% CPU)</sub> | **2,598**<br><sub>(217 MiB / 46.9% CPU · 325 MiB/s · 721.4 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **3,497**<br><sub>(204 MiB / 43.6% CPU · 437 MiB/s · 498.4 µs CPU/req)</sub> | **1,159**<br><sub>(54 MiB / 44.5% CPU · 145 MiB/s · 1534.6 µs CPU/req)</sub> | **3,072**<br><sub>(59 MiB / 44.7% CPU · 384 MiB/s · 581.5 µs CPU/req)</sub> | **0**<br><sub>(89 MiB / 0.2% CPU)</sub> | **2,598**<br><sub>(221 MiB / 49.6% CPU · 325 MiB/s · 763.2 µs CPU/req)</sub> |

Linux nginx H1/H2/H3 POST completed (nginx.org mainline). TWP÷YARP H1 ≈ **1.5×**; H2→H1 ≈ **1.2×**; H3 ≈ **1.1×**. TWP÷nginx H3 ≈ **6×**.

### macOS — POST 64 KiB request + 64 KiB response

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `db08dbfe6`. Source: Actions [48027250896](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027250896) (`compare-post`).

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · plain | **672**<br><sub>(172 MiB / 34.2% CPU · 84 MiB/s · 1529.3 µs CPU/req)</sub> | 🥇 **1,150**<br><sub>(97 MiB / 23.9% CPU · 144 MiB/s · 624.2 µs CPU/req)</sub> | **818**<br><sub>(peak 845 · 129 MiB / 26.5% CPU · 102 MiB/s · 970.2 µs CPU/req)</sub> | **672**<br><sub>(136 MiB / 44.8% CPU · 84 MiB/s · 2001.5 µs CPU/req)</sub> | **725**<br><sub>(239 MiB / 36.9% CPU · 91 MiB/s · 1528.3 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **4,207**<br><sub>(229 MiB / 34.3% CPU · 526 MiB/s · 244.9 µs CPU/req)</sub> | **4,054**<br><sub>(86 MiB / 16.1% CPU · 507 MiB/s · 119.5 µs CPU/req)</sub> | **3,488**<br><sub>(113 MiB / 21.9% CPU · 436 MiB/s · 188.1 µs CPU/req)</sub> | **2,793**<br><sub>(133 MiB / 22.1% CPU · 349 MiB/s · 237.5 µs CPU/req)</sub> | **3,607**<br><sub>(174 MiB / 35.2% CPU · 451 MiB/s · 292.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

### Windows — lossy / high-RTT (H2 HOL / H3 loss)

Userspace **5 ms** one-way delay + **1%** TCP connection stall (H1/H2); UDP is **loss% only** (no per-datagram delay; MsQuic-safe) + **1%** datagram drop (H3); **64 KiB** GET. Median of **3** repeats on `windows-latest` @ `db08dbfe6` — [48027256701](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027256701) (`compare-lossy`).

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).


| Client | Origin | TWP | nginx | YARP |
|---|---|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | **667**<br><sub>(87 MiB / 3.2% CPU · 42 MiB/s · 194.8 µs CPU/req)</sub> | **655**<br><sub>(144 MiB / 20.9% CPU · 41 MiB/s · 1277.8 µs CPU/req)</sub> | 🥇 **669**<br><sub>(126 MiB / 4.2% CPU · 42 MiB/s · 251.0 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | 🥇 **248**<br><sub>(141 MiB / 3.4% CPU · 15 MiB/s · 547.2 µs CPU/req)</sub> | **244**<br><sub>(145 MiB / 8.2% CPU · 15 MiB/s · 1351.4 µs CPU/req)</sub> | **238**<br><sub>(121 MiB / 3.0% CPU · 15 MiB/s · 501.5 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **768**<br><sub>(130 MiB / 17.3% CPU · 48 MiB/s · 903.6 µs CPU/req)</sub> | *Not possible (no QUIC)* | **564**<br><sub>(153 MiB / 26.9% CPU · 35 MiB/s · 1909.3 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **255**<br><sub>(132 MiB / 2.1% CPU · 16 MiB/s · 337.8 µs CPU/req)</sub> | **252**<br><sub>(130 MiB / 2.1% CPU · 16 MiB/s · 340.1 µs CPU/req)</sub> | **239**<br><sub>(110 MiB / 3.2% CPU · 15 MiB/s · 539.4 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | **224**<br><sub>(122 MiB / 1.7% CPU · 14 MiB/s · 304.1 µs CPU/req)</sub> | *Not possible* | 🥇 **238**<br><sub>(118 MiB / 3.1% CPU · 15 MiB/s · 521.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | **223**<br><sub>(125 MiB / 1.4% CPU · 14 MiB/s · 259.7 µs CPU/req)</sub> | *Not possible* | 🥇 **242**<br><sub>(126 MiB / 1.2% CPU · 15 MiB/s · 198.3 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | **973**<br><sub>(118 MiB / 10.9% CPU · 61 MiB/s · 448.8 µs CPU/req)</sub> | *Not possible* | 🥇 **1,300**<br><sub>(188 MiB / 27.4% CPU · 81 MiB/s · 844.0 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **783**<br><sub>(135 MiB / 19.2% CPU · 49 MiB/s · 980.7 µs CPU/req)</sub> | *Not possible (no QUIC)* | **571**<br><sub>(153 MiB / 27.8% CPU · 36 MiB/s · 1946.4 µs CPU/req)</sub> |

H1, H2, and H3 loss sustain are in the table. Prefer the ratio columns.

### Linux — lossy / high-RTT (H2 HOL / H3 loss)

Median of **3** repeats @ `db08dbfe6`. Source: [48027256701](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027256701) (`compare-lossy`; lossy H3 uses `quic-http3`, UDP drop-only).


| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | **1,212**<br><sub>(81 MiB / 7.0% CPU · 76 MiB/s · 230.9 µs CPU/req)</sub> | 🥇 **1,218**<br><sub>(41 MiB / 6.7% CPU · 76 MiB/s · 220.7 µs CPU/req)</sub> | **1,216**<br><sub>(50 MiB / 4.0% CPU · 76 MiB/s · 132.5 µs CPU/req)</sub> | **1,213**<br><sub>(86 MiB / 6.9% CPU · 76 MiB/s · 228.9 µs CPU/req)</sub> | **1,213**<br><sub>(102 MiB / 11.1% CPU · 76 MiB/s · 364.4 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | 🥇 **625**<br><sub>(116 MiB / 7.8% CPU · 39 MiB/s · 496.2 µs CPU/req)</sub> | **579**<br><sub>(40 MiB / 6.8% CPU · 36 MiB/s · 472.3 µs CPU/req)</sub> | **549**<br><sub>(50 MiB / 4.3% CPU · 34 MiB/s · 311.8 µs CPU/req)</sub> | **510**<br><sub>(88 MiB / 4.6% CPU · 32 MiB/s · 357.8 µs CPU/req)</sub> | **513**<br><sub>(101 MiB / 8.1% CPU · 32 MiB/s · 631.2 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | **1,145**<br><sub>(123 MiB / 20.3% CPU · 72 MiB/s · 710.4 µs CPU/req)</sub> | 🥇 **1,149**<br><sub>(53 MiB / 22.7% CPU · 72 MiB/s · 789.3 µs CPU/req)</sub> | **1,119**<br><sub>(66 MiB / 16.8% CPU · 70 MiB/s · 599.9 µs CPU/req)</sub> | **1,082**<br><sub>(97 MiB / 24.8% CPU · 68 MiB/s · 917.8 µs CPU/req)</sub> | **1,108**<br><sub>(185 MiB / 29.8% CPU · 69 MiB/s · 1076.7 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **655**<br><sub>(137 MiB / 5.2% CPU · 41 MiB/s · 317.0 µs CPU/req)</sub> | **594**<br><sub>(34 MiB / 3.7% CPU · 37 MiB/s · 248.4 µs CPU/req)</sub> | **538**<br><sub>(42 MiB / 2.1% CPU · 34 MiB/s · 155.5 µs CPU/req)</sub> | **511**<br><sub>(85 MiB / 2.5% CPU · 32 MiB/s · 197.3 µs CPU/req)</sub> | **513**<br><sub>(92 MiB / 4.6% CPU · 32 MiB/s · 360.7 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | **502**<br><sub>(114 MiB / 6.7% CPU · 31 MiB/s · 532.7 µs CPU/req)</sub> | *Not possible* | 🥇 **557**<br><sub>(51 MiB / 4.8% CPU · 35 MiB/s · 341.6 µs CPU/req)</sub> | **507**<br><sub>(87 MiB / 5.4% CPU · 32 MiB/s · 423.0 µs CPU/req)</sub> | **515**<br><sub>(104 MiB / 9.5% CPU · 32 MiB/s · 736.7 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | **508**<br><sub>(119 MiB / 4.8% CPU · 32 MiB/s · 374.3 µs CPU/req)</sub> | *Not possible* | 🥇 **593**<br><sub>(51 MiB / 3.5% CPU · 37 MiB/s · 238.0 µs CPU/req)</sub> | **511**<br><sub>(90 MiB / 3.6% CPU · 32 MiB/s · 283.2 µs CPU/req)</sub> | **512**<br><sub>(105 MiB / 6.4% CPU · 32 MiB/s · 503.6 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | **1,296**<br><sub>(117 MiB / 20.1% CPU · 81 MiB/s · 619.2 µs CPU/req)</sub> | *Not possible* | 🥇 **1,353**<br><sub>(69 MiB / 17.6% CPU · 85 MiB/s · 518.8 µs CPU/req)</sub> | **1,346**<br><sub>(98 MiB / 25.2% CPU · 84 MiB/s · 750.4 µs CPU/req)</sub> | **1,293**<br><sub>(186 MiB / 29.6% CPU · 81 MiB/s · 915.8 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | **1,375**<br><sub>(131 MiB / 18.8% CPU · 86 MiB/s · 547.2 µs CPU/req)</sub> | **0**<br><sub>(peak 2,178 · 62 MiB / 18.5% CPU)</sub> | **2,163**<br><sub>(68 MiB / 17.7% CPU · 135 MiB/s · 326.6 µs CPU/req)</sub> | 🥇 **2,214**<br><sub>(97 MiB / 26.9% CPU · 138 MiB/s · 485.1 µs CPU/req)</sub> | **1,513**<br><sub>(174 MiB / 29.3% CPU · 95 MiB/s · 774.2 µs CPU/req)</sub> |

TWP H2 HOL ≫ YARP (~**7.8×**). H3 TWP÷YARP ≈ **1.07×**.

### macOS — lossy / high-RTT (H2 HOL / H3 loss)

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `db08dbfe6`. Source: [48027256701](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027256701) (`compare-lossy`; lossy H3 uses `quic-http3`, UDP drop-only).

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · plain | **554**<br><sub>(143 MiB / 22.4% CPU · 35 MiB/s · 1213.2 µs CPU/req)</sub> | **702**<br><sub>(97 MiB / 12.8% CPU · 44 MiB/s · 544.7 µs CPU/req)</sub> | **586**<br><sub>(123 MiB / 16.8% CPU · 37 MiB/s · 857.1 µs CPU/req)</sub> | 🥇 **788**<br><sub>(131 MiB / 28.6% CPU · 49 MiB/s · 1090.7 µs CPU/req)</sub> | **482**<br><sub>(224 MiB / 27.2% CPU · 30 MiB/s · 1690.3 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **160**<br><sub>(163 MiB / 2.6% CPU · 10.0 MiB/s · 485.0 µs CPU/req)</sub> | **140**<br><sub>(73 MiB / 0.9% CPU · 8.8 MiB/s · 194.7 µs CPU/req)</sub> | **152**<br><sub>(102 MiB / 1.2% CPU · 9.5 MiB/s · 242.9 µs CPU/req)</sub> | **128**<br><sub>(127 MiB / 1.7% CPU · 8.0 MiB/s · 398.7 µs CPU/req)</sub> | **143**<br><sub>(152 MiB / 2.6% CPU · 9.0 MiB/s · 554.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

### Architecture-sensitive

These runs isolate slow app readers, origin-early response, HTTP/2 duplex, and WebSocket echo. Treat them as shape tests: see [Technique 1: concurrency sweep as a shape test](Performance-Profiling#user-content-technique-1-concurrency-sweep-as-a-shape-test).

Median of **3** repeats on matched 4 vCPU / 16 GiB runners @ `db08dbfe6` ([48035299073](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035299073)). Slow consumer = 256 KiB GET, 16 KiB read + 8 ms sleep. Early response = 64 KiB POST, origin writes after 8 KiB. Duplex HTTP/2 = overlapping 64 KiB POST on H2 TLS↔H2 TLS. WebSocket row = H1 Upgrade echo round-trips/sec (not RFC 8441; see WebSocket RFC 8441 table below).

Lossy-link runs (slow **network**) are already published above; they are not a slow **app** reader.

#### Windows


*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Scenario | Client | Origin | TWP | nginx | YARP |
|---|---|---|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | **248**<br><sub>(96 MiB / 6.3% CPU · 62 MiB/s · 1015.3 µs CPU/req)</sub> | **221**<br><sub>(146 MiB / 24.5% CPU · 55 MiB/s · 4438.0 µs CPU/req)</sub> | 🥇 **248**<br><sub>(116 MiB / 6.4% CPU · 62 MiB/s · 1031.1 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | **256**<br><sub>(134 MiB / 4.2% CPU · 64 MiB/s · 655.7 µs CPU/req)</sub> | **243**<br><sub>(145 MiB / 20.4% CPU · 61 MiB/s · 3355.6 µs CPU/req)</sub> | 🥇 **256**<br><sub>(126 MiB / 4.6% CPU · 64 MiB/s · 720.9 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | **150**<br><sub>(108 MiB / 46.1% CPU · 37 MiB/s · 12298.9 µs CPU/req)</sub> | *Not possible (no QUIC)* | 🥇 **226**<br><sub>(164 MiB / 42.2% CPU · 57 MiB/s · 7459.6 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **5,013**<br><sub>(108 MiB / 43.7% CPU · 627 MiB/s · 348.4 µs CPU/req)</sub> | **339**<br><sub>(146 MiB / 24.5% CPU · 42 MiB/s · 2890.0 µs CPU/req)</sub> | **3,511**<br><sub>(144 MiB / 53.8% CPU · 439 MiB/s · 613.2 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | 🥇 **7,162**<br><sub>(194 MiB / 46.1% CPU · 895 MiB/s · 257.4 µs CPU/req)</sub> | **670**<br><sub>(149 MiB / 25.0% CPU · 84 MiB/s · 1492.8 µs CPU/req)</sub> | **7,002**<br><sub>(138 MiB / 47.0% CPU · 875 MiB/s · 268.3 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **2,944**<br><sub>(162 MiB / 45.4% CPU · 368 MiB/s · 616.8 µs CPU/req)</sub> | *Not possible (no QUIC)* | **2,034**<br><sub>(222 MiB / 51.7% CPU · 254 MiB/s · 1017.7 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · plain | HTTP/1 · plain | **256**<br><sub>(126 MiB / 4.0% CPU · 64 MiB/s · 622.4 µs CPU/req)</sub> | **254**<br><sub>(130 MiB / 4.0% CPU · 63 MiB/s · 622.3 µs CPU/req)</sub> | 🥇 **256**<br><sub>(114 MiB / 1.8% CPU · 64 MiB/s · 275.0 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/2 · TLS | **244**<br><sub>(166 MiB / 7.7% CPU · 61 MiB/s · 1262.3 µs CPU/req)</sub> | *Not possible* | 🥇 **248**<br><sub>(143 MiB / 8.3% CPU · 62 MiB/s · 1344.1 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **3,085**<br><sub>(170 MiB / 41.0% CPU · 386 MiB/s · 531.8 µs CPU/req)</sub> | *Not possible* | **2,798**<br><sub>(180 MiB / 53.3% CPU · 350 MiB/s · 761.8 µs CPU/req)</sub> |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **5,897**<br><sub>(184 MiB / 41.5% CPU · 737 MiB/s · 281.6 µs CPU/req)</sub> | *Not possible* | **5,607**<br><sub>(200 MiB / 52.6% CPU · 701 MiB/s · 375.2 µs CPU/req)</sub> |
| Duplex (WebSocket / H1 Upgrade) | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **24,480**<br><sub>(100 MiB / 43.8% CPU · 71.6 µs CPU/req)</sub> | **18,476**<br><sub>(145 MiB / 24.6% CPU · 53.3 µs CPU/req)</sub> | **24,434**<br><sub>(89 MiB / 46.3% CPU · 75.9 µs CPU/req)</sub> |

#### Linux


| Scenario | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | **469**<br><sub>(83 MiB / 7.8% CPU · 117 MiB/s · 666.1 µs CPU/req)</sub> | **472**<br><sub>(41 MiB / 15.8% CPU · 118 MiB/s · 1344.1 µs CPU/req)</sub> | 🥇 **473**<br><sub>(50 MiB / 5.6% CPU · 118 MiB/s · 473.5 µs CPU/req)</sub> | **473**<br><sub>(95 MiB / 7.8% CPU · 118 MiB/s · 662.7 µs CPU/req)</sub> | **470**<br><sub>(123 MiB / 12.4% CPU · 117 MiB/s · 1054.7 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | **480**<br><sub>(121 MiB / 11.3% CPU · 120 MiB/s · 939.4 µs CPU/req)</sub> | **481**<br><sub>(40 MiB / 12.7% CPU · 120 MiB/s · 1058.7 µs CPU/req)</sub> | 🥇 **482**<br><sub>(49 MiB / 8.0% CPU · 120 MiB/s · 661.8 µs CPU/req)</sub> | **480**<br><sub>(104 MiB / 7.2% CPU · 120 MiB/s · 599.2 µs CPU/req)</sub> | **480**<br><sub>(124 MiB / 13.0% CPU · 120 MiB/s · 1085.2 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | **466**<br><sub>(111 MiB / 42.2% CPU · 116 MiB/s · 3627.3 µs CPU/req)</sub> | **474**<br><sub>(53 MiB / 18.2% CPU · 118 MiB/s · 1535.7 µs CPU/req)</sub> | **474**<br><sub>(56 MiB / 8.9% CPU · 118 MiB/s · 754.4 µs CPU/req)</sub> | 🥇 **474**<br><sub>(109 MiB / 18.8% CPU · 119 MiB/s · 1581.9 µs CPU/req)</sub> | **461**<br><sub>(158 MiB / 48.3% CPU · 115 MiB/s · 4195.4 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | **11,596**<br><sub>(92 MiB / 40.8% CPU · 1,450 MiB/s · 140.8 µs CPU/req)</sub> | **9,688**<br><sub>(peak 9,692 · 42 MiB / 45.6% CPU · 1,211 MiB/s · 188.2 µs CPU/req)</sub> | 🥇 **12,126**<br><sub>(54 MiB / 44.3% CPU · 1,516 MiB/s · 146.2 µs CPU/req)</sub> | **0**<br><sub>(peak 64 · 87 MiB / 2.0% CPU)</sub> | **7,588**<br><sub>(132 MiB / 54.3% CPU · 949 MiB/s · 286.3 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | **5,890**<br><sub>(188 MiB / 42.7% CPU · 736 MiB/s · 290.1 µs CPU/req)</sub> | **5,013**<br><sub>(peak 5,149 · 48 MiB / 44.4% CPU · 627 MiB/s · 354.1 µs CPU/req)</sub> | 🥇 **5,973**<br><sub>(54 MiB / 43.8% CPU · 747 MiB/s · 293.1 µs CPU/req)</sub> | **0**<br><sub>(peak 5,902 · 100 MiB / 44.5% CPU)</sub> | **4,986**<br><sub>(135 MiB / 49.4% CPU · 623 MiB/s · 396.2 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **3,027**<br><sub>(188 MiB / 43.5% CPU · 378 MiB/s · 574.8 µs CPU/req)</sub> | **1,124**<br><sub>(53 MiB / 45.5% CPU · 140 MiB/s · 1619.2 µs CPU/req)</sub> | **2,433**<br><sub>(58 MiB / 42.2% CPU · 304 MiB/s · 694.3 µs CPU/req)</sub> | **0**<br><sub>(85 MiB / 0.1% CPU)</sub> | **1,947**<br><sub>(226 MiB / 49.1% CPU · 243 MiB/s · 1008.1 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · plain | HTTP/1 · plain | **480**<br><sub>(117 MiB / 7.2% CPU · 120 MiB/s · 599.4 µs CPU/req)</sub> | **481**<br><sub>(34 MiB / 10.0% CPU · 120 MiB/s · 832.3 µs CPU/req)</sub> | 🥇 **482**<br><sub>(40 MiB / 4.6% CPU · 121 MiB/s · 384.2 µs CPU/req)</sub> | **480**<br><sub>(99 MiB / 4.4% CPU · 120 MiB/s · 367.5 µs CPU/req)</sub> | **480**<br><sub>(105 MiB / 8.2% CPU · 120 MiB/s · 682.5 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/2 · TLS | **472**<br><sub>(156 MiB / 20.6% CPU · 118 MiB/s · 1747.2 µs CPU/req)</sub> | *Not possible* | **472**<br><sub>(58 MiB / 18.5% CPU · 118 MiB/s · 1567.5 µs CPU/req)</sub> | 🥇 **473**<br><sub>(97 MiB / 16.8% CPU · 118 MiB/s · 1418.1 µs CPU/req)</sub> | **472**<br><sub>(127 MiB / 26.5% CPU · 118 MiB/s · 2243.9 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **5,047**<br><sub>(187 MiB / 36.6% CPU · 631 MiB/s · 290.2 µs CPU/req)</sub> | *Not possible* | **2,830**<br><sub>(58 MiB / 29.6% CPU · 354 MiB/s · 418.4 µs CPU/req)</sub> | **0**<br><sub>(peak 3,504 · 104 MiB / 36.5% CPU)</sub> | **3,855**<br><sub>(171 MiB / 49.7% CPU · 482 MiB/s · 515.2 µs CPU/req)</sub> |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **5,850**<br><sub>(189 MiB / 34.8% CPU · 731 MiB/s · 238.0 µs CPU/req)</sub> | *Not possible* | **3,221**<br><sub>(57 MiB / 27.7% CPU · 403 MiB/s · 344.2 µs CPU/req)</sub> | **0**<br><sub>(peak 3,747 · 101 MiB / 33.2% CPU)</sub> | **4,342**<br><sub>(171 MiB / 48.0% CPU · 543 MiB/s · 442.0 µs CPU/req)</sub> |
| Duplex (WebSocket / H1 Upgrade) | HTTP/1 · TLS | HTTP/1 · plain | **40,840**<br><sub>(96 MiB / 37.7% CPU · 36.9 µs CPU/req)</sub> | 🥇 **52,817**<br><sub>(42 MiB / 35.3% CPU · 26.7 µs CPU/req)</sub> | **50,164**<br><sub>(48 MiB / 39.1% CPU · 31.2 µs CPU/req)</sub> | **47,186**<br><sub>(84 MiB / 40.9% CPU · 34.6 µs CPU/req)</sub> | **38,497**<br><sub>(82 MiB / 40.0% CPU · 41.5 µs CPU/req)</sub> |

#### macOS

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `db08dbfe6`. Source: Actions [48035299073](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035299073) (`compare-arch`).

| Scenario | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **211**<br><sub>(138 MiB / 34.1% CPU · 53 MiB/s · 4863.2 µs CPU/req)</sub> | **128**<br><sub>(98 MiB / 6.6% CPU · 32 MiB/s · 1543.3 µs CPU/req)</sub> | **160**<br><sub>(117 MiB / 14.4% CPU · 40 MiB/s · 2707.7 µs CPU/req)</sub> | **146**<br><sub>(147 MiB / 21.6% CPU · 36 MiB/s · 4451.5 µs CPU/req)</sub> | **209**<br><sub>(212 MiB / 36.0% CPU · 52 MiB/s · 5167.7 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | **592**<br><sub>(165 MiB / 29.1% CPU · 74 MiB/s · 1476.7 µs CPU/req)</sub> | 🥇 **1,210**<br><sub>(100 MiB / 22.6% CPU · 151 MiB/s · 560.4 µs CPU/req)</sub> | **623**<br><sub>(121 MiB / 23.5% CPU · 78 MiB/s · 1129.8 µs CPU/req)</sub> | **825**<br><sub>(138 MiB / 41.9% CPU · 103 MiB/s · 1522.6 µs CPU/req)</sub> | **529**<br><sub>(231 MiB / 38.2% CPU · 66 MiB/s · 2165.4 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · plain | HTTP/1 · plain | **96**<br><sub>(165 MiB / 1.8% CPU · 24 MiB/s · 558.6 µs CPU/req)</sub> | 🥇 **96**<br><sub>(73 MiB / 2.3% CPU · 24 MiB/s · 728.9 µs CPU/req)</sub> | **96**<br><sub>(98 MiB / 1.9% CPU · 24 MiB/s · 595.6 µs CPU/req)</sub> | **91**<br><sub>(144 MiB / 2.3% CPU · 23 MiB/s · 745.1 µs CPU/req)</sub> | **93**<br><sub>(156 MiB / 3.5% CPU · 23 MiB/s · 1142.4 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| Duplex (WebSocket / H1 Upgrade) | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

Slow consumer is sleep-bound; H1/H2/H3 sit in the same band. Prefer the ratio columns for early-response, duplex, and WebSocket rows.

### TLS termination cost (H1 TLS → cleartext origin)

Isolates keep-alive tiny GET vs **new connection per request** (handshake-dominated) vs keep-alive **256 KiB**. Product comparison uses RPS and end-to-end latency; TWP can also capture `ClientTlsTiming` when `TWP_RPS_CAPTURE_TLS=1` (child process) — nginx/YARP have no equivalent hook.

#### Windows

Median of **3** repeats on `windows-latest` @ `db08dbfe6`. Source: Actions [48027261781](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027261781). Absolute RPS on GHA swings hard; prefer **TWP÷YARP**.


*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Workload | TWP | nginx | YARP |
|---|---:|---:|---:|
| Keep-alive · tiny GET | 🥇 **17,072**<br><sub>(93 MiB / 46.4% CPU · 108.6 µs CPU/req)</sub> | **8,724**<br><sub>(144 MiB / 23.8% CPU · 109.1 µs CPU/req)</sub> | **15,654**<br><sub>(107 MiB / 50.5% CPU · 128.9 µs CPU/req)</sub> |
| New-connection · tiny GET | 🥇 **926**<br><sub>(87 MiB / 0.9% CPU · 40.6 µs CPU/req)</sub> | **311**<br><sub>(143 MiB / 1.6% CPU · 200.4 µs CPU/req)</sub> | **909**<br><sub>(116 MiB)</sub> |
| Keep-alive · 256 KiB GET | 🥇 **2,758**<br><sub>(129 MiB / 42.9% CPU · 689 MiB/s · 622.4 µs CPU/req)</sub> | **161**<br><sub>(145 MiB / 24.6% CPU · 40 MiB/s · 6120.4 µs CPU/req)</sub> | **2,443**<br><sub>(142 MiB / 45.3% CPU · 611 MiB/s · 742.3 µs CPU/req)</sub> |

#### Linux

Median of **3** repeats @ `db08dbfe6`. Source: Actions [48027261781](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027261781).


| Workload | TWP | nginx | HAProxy | Envoy | YARP |
|---|---:|---:|---:|---:|---:|
| Keep-alive · tiny GET | **24,239**<br><sub>(72 MiB / 44.1% CPU · 72.8 µs CPU/req)</sub> | 🥇 **29,616**<br><sub>(41 MiB / 41.6% CPU · 56.2 µs CPU/req)</sub> | **28,030**<br><sub>(48 MiB / 44.8% CPU · 64.0 µs CPU/req)</sub> | **16,535**<br><sub>(85 MiB / 60.4% CPU · 146.1 µs CPU/req)</sub> | **20,261**<br><sub>(91 MiB / 48.1% CPU · 94.9 µs CPU/req)</sub> |
| New-connection · tiny GET | **1,663**<br><sub>(91 MiB / 0.5% CPU · 12.0 µs CPU/req)</sub> | 🥇 **1,727**<br><sub>(42 MiB)</sub> | **1,673**<br><sub>(49 MiB)</sub> | **1,568**<br><sub>(88 MiB)</sub> | **1,633**<br><sub>(98 MiB / 0.2% CPU · 6.1 µs CPU/req)</sub> |
| Keep-alive · 256 KiB GET | **2,821**<br><sub>(90 MiB / 33.9% CPU · 705 MiB/s · 480.4 µs CPU/req)</sub> | **1,696**<br><sub>(40 MiB / 54.3% CPU · 424 MiB/s · 1280.3 µs CPU/req)</sub> | 🥇 **3,070**<br><sub>(50 MiB / 32.3% CPU · 767 MiB/s · 420.5 µs CPU/req)</sub> | **2,742**<br><sub>(102 MiB / 36.4% CPU · 685 MiB/s · 531.6 µs CPU/req)</sub> | **2,392**<br><sub>(130 MiB / 44.9% CPU · 598 MiB/s · 750.0 µs CPU/req)</sub> |

#### macOS

Median of **3** repeats on `macos-15` @ `4a97cb0d`. Source: Actions [44654011228](https://github.com/justcoding121/titanium-web-proxy/actions/runs/44654011228). These cells were not re-measured @ `db08dbfe6` (macOS TCP TLS 1.3 is blocked by the same upstream issue).

| Workload | TWP | nginx | HAProxy | Envoy | YARP |
|---|---:|---:|---:|---:|---:|
| Keep-alive · tiny GET | 🥇 **18,819**<br><sub>(131 MiB / 31.7% CPU · 50.5 µs CPU/req)</sub> | **15,336**<br><sub>(85 MiB / 15.3% CPU · 30.0 µs CPU/req)</sub> | **15,363**<br><sub>(114 MiB / 23.1% CPU · 45.1 µs CPU/req)</sub> | **9,517**<br><sub>(123 MiB / 29.1% CPU · 91.7 µs CPU/req)</sub> | **16,532**<br><sub>(158 MiB / 29.6% CPU · 53.7 µs CPU/req)</sub> |
| New-connection · tiny GET | **110**<br><sub>(103 MiB / 0.1% CPU · 40.9 µs CPU/req)</sub> | **623**<br><sub>(85 MiB)</sub> | **608**<br><sub>(106 MiB)</sub> | 🥇 **643**<br><sub>(132 MiB / 0.1% CPU · 2.8 µs CPU/req)</sub> | **109**<br><sub>(133 MiB)</sub> |
| Keep-alive · 256 KiB GET | **2,131**<br><sub>(190 MiB / 31.0% CPU · 533 MiB/s · 436.7 µs CPU/req)</sub> | **1,384**<br><sub>(85 MiB / 18.0% CPU · 346 MiB/s · 389.3 µs CPU/req)</sub> | 🥇 **2,361**<br><sub>(119 MiB / 26.4% CPU · 590 MiB/s · 335.2 µs CPU/req)</sub> | **1,977**<br><sub>(156 MiB / 25.9% CPU · 494 MiB/s · 393.5 µs CPU/req)</sub> | **1,973**<br><sub>(191 MiB / 33.1% CPU · 493 MiB/s · 504.1 µs CPU/req)</sub> |

Prefer **TWP÷YARP** in the table. Absolute RPS on GHA swings hard. New-connection is Darwin SslStream-bound for TWP and YARP (handshake p99 SLO **500 ms** on macOS only — Win/Linux stay at **200 ms**).

## Unary gRPC (H2 TLS)

Unary Echo **RPC/s** @ c=64 over H2 TLS→H2 TLS for Titanium, YARP, nginx (`grpc_pass`), HAProxy, and Envoy (OS-possible peers only). Not folded into the architecture-sensitive tables. Median of **3** repeats. Windows and Linux @ `db08dbfe6` — [48035314282](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035314282). macOS rows stay @ `4a97cb0d` (not re-measured; macOS TCP TLS 1.3 is blocked upstream).

| OS | Titanium | YARP | nginx | HAProxy | Envoy |
|---|---:|---:|---:|---:|---:|
| Windows | 🥇 **71,899**<br><sub>(137 MiB / 35.1% CPU · 19.5 µs CPU/req)</sub> | **51,468**<br><sub>(125 MiB / 43.9% CPU · 34.1 µs CPU/req)</sub> | **0**<br><sub>(146 MiB / 24.7% CPU)</sub> | *Not possible* | *Not possible* |
| Linux | 🥇 **31,383**<br><sub>(140 MiB / 28.1% CPU · 35.9 µs CPU/req)</sub> | **20,850**<br><sub>(114 MiB / 38.7% CPU · 74.3 µs CPU/req)</sub> | **0**<br><sub>(45 MiB / 45.0% CPU)</sub> | **15,806**<br><sub>(47 MiB / 44.3% CPU · 112.1 µs CPU/req)</sub> | **16,851**<br><sub>(84 MiB / 58.1% CPU · 137.8 µs CPU/req)</sub> |
| macOS | 🥇 **15,751**<br><sub>(177 MiB / 19.8% CPU · 37.8 µs CPU/req)</sub> | **14,312**<br><sub>(185 MiB / 35.6% CPU · 74.6 µs CPU/req)</sub> | **0**<br><sub>(85 MiB / 3.0% CPU)</sub> | **0**<br><sub>(109 MiB / 19.3% CPU)</sub> | **15,190**<br><sub>(121 MiB / 30.4% CPU · 59.9 µs CPU/req)</sub> |

## Unary gRPC (H2 TLS → h2c)

Unary Echo **RPC/s** @ c=64 over **H2 TLS → h2c** (edge TLS, cleartext H2 origin). Peers: Titanium, YARP, HAProxy, Envoy. Mode: `compare-grpc` (`*-grpc-h2c`). Median of **3** repeats. Windows and Linux @ `db08dbfe6` — [48035314282](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035314282). macOS rows stay @ `4a97cb0d` (not re-measured; macOS TCP TLS 1.3 is blocked upstream).

*Not possible:* **nginx** column omitted (no H2 upstream).

| OS | Titanium | YARP | HAProxy | Envoy |
|---|---:|---:|---:|---:|
| Windows | 🥇 **54,664**<br><sub>(141 MiB / 33.0% CPU · 24.2 µs CPU/req)</sub> | **36,112**<br><sub>(136 MiB / 47.6% CPU · 52.7 µs CPU/req)</sub> | *Not possible* | *Not possible* |
| Linux | 🥇 **64,416**<br><sub>(124 MiB / 28.4% CPU · 17.6 µs CPU/req)</sub> | **43,188**<br><sub>(114 MiB / 36.2% CPU · 33.5 µs CPU/req)</sub> | **37,071**<br><sub>(47 MiB / 40.4% CPU · 43.6 µs CPU/req)</sub> | **46,081**<br><sub>(84 MiB / 46.1% CPU · 40.0 µs CPU/req)</sub> |
| macOS | 🥇 **18,100**<br><sub>(178 MiB / 29.0% CPU · 48.0 µs CPU/req)</sub> | **17,795**<br><sub>(183 MiB / 31.1% CPU · 52.5 µs CPU/req)</sub> | **12,050**<br><sub>(123 MiB / 23.0% CPU · 57.3 µs CPU/req)</sub> | **14,932**<br><sub>(120 MiB / 28.3% CPU · 56.8 µs CPU/req)</sub> |

## WebSocket (H1 TLS → H1 TLS)

WebSocket echo round-trips/sec over **dual-TLS** H1 (`proxy_ssl` style). Mode: `compare-ws-h1tls` (`*-duplex-ws-h1tls`). Median of **3** repeats. Windows and Linux @ `db08dbfe6` — [48035329281](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035329281). macOS rows stay @ `4a97cb0d` (not re-measured; macOS TCP TLS 1.3 is blocked upstream).

| OS | Titanium | YARP | nginx | HAProxy | Envoy |
|---|---:|---:|---:|---:|---:|
| Windows | 🥇 **26,008**<br><sub>(104 MiB / 44.9% CPU · 69.0 µs CPU/req)</sub> | **25,604**<br><sub>(92 MiB / 46.2% CPU · 72.1 µs CPU/req)</sub> | **17,165**<br><sub>(145 MiB / 24.9% CPU · 57.9 µs CPU/req)</sub> | *Not possible* | *Not possible* |
| Linux | **34,961**<br><sub>(115 MiB / 37.6% CPU · 43.0 µs CPU/req)</sub> | **32,521**<br><sub>(97 MiB / 39.6% CPU · 48.7 µs CPU/req)</sub> | 🥇 **44,130**<br><sub>(45 MiB / 36.5% CPU · 33.1 µs CPU/req)</sub> | **41,811**<br><sub>(49 MiB / 39.6% CPU · 37.9 µs CPU/req)</sub> | **40,727**<br><sub>(85 MiB / 38.9% CPU · 38.2 µs CPU/req)</sub> |
| macOS | **13,551**<br><sub>(134 MiB / 27.3% CPU · 60.4 µs CPU/req)</sub> | **15,210**<br><sub>(162 MiB / 26.3% CPU · 52.0 µs CPU/req)</sub> | **14,510**<br><sub>(93 MiB / 11.7% CPU · 24.1 µs CPU/req)</sub> | 🥇 **15,939**<br><sub>(110 MiB / 19.1% CPU · 36.0 µs CPU/req)</sub> | **15,396**<br><sub>(123 MiB / 19.5% CPU · 38.1 µs CPU/req)</sub> |

## WebSocket (H2 TLS 8441 → H1)

WebSocket echo over **RFC 8441** extended CONNECT (H2 TLS client → H1 plain origin). Mode: `compare-ws-h2` (`*-duplex-ws-h2`).

The probe client sets `NoDelay` and writes each HTTP/2 frame as one TLS record. Median of **3** repeats. Windows and Linux @ `db08dbfe6` — [48035347636](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035347636). macOS rows stay @ `4a97cb0d` (not re-measured; macOS TCP TLS 1.3 is blocked upstream).

*Not possible:* **nginx** column omitted (no RFC 8441 extended CONNECT).

| OS | Titanium | YARP | HAProxy | Envoy |
|---|---:|---:|---:|---:|
| Windows | 🥇 **30,858**<br><sub>(177 MiB / 50.6% CPU · 65.6 µs CPU/req)</sub> | **0**<br><sub>(182 MiB / 20.3% CPU)</sub> | *Not possible* | *Not possible* |
| Linux | **33,574**<br><sub>(168 MiB / 41.3% CPU · 49.2 µs CPU/req)</sub> | **0**<br><sub>(264 MiB / 46.7% CPU)</sub> | 🥇 **36,487**<br><sub>(49 MiB / 38.5% CPU · 42.2 µs CPU/req)</sub> | **0**<br><sub>(81 MiB / 0.4% CPU)</sub> |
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

### Arm shards (comparison groups)

`--arm-shard` takes a comparison-group key (`h1c-h1c`, from `--print-groups`), not an `i/n` index, so a re-run measures the same row after a peer install flake. `i/n` remains for smoke modes. Paste unions `rps-csv-<os>-shard-*` (`paste-compare-product-wiki.ps1 -RunIds …`). Table “Source: Actions” may list several run URLs for one table — **do not mix SHAs**. A single-row leg allows **60** minutes of ramp and **75** minutes overall. Free GitHub accounts run **20** jobs at once, **5** of them macOS. Give a full suite a quiet window: do not push pull requests or start other macOS jobs while it runs. Re-run infrastructure failures only (`gh run rerun --failed`). A failed gate is a finding and is never re-rolled; publish the last attempt, never the best of several. The RPS tables on this page are @ `db08dbfe6` (net10.0 IL on .NET **11.0.0**): product [48015642637](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48015642637), saturation [48015647738](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48015647738), bodies [48027244876](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027244876), POST [48027250896](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027250896), lossy [48027256701](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027256701), arch [48035299073](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035299073), TLS cost [48027261781](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48027261781), gRPC [48035314282](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035314282), WebSocket H1 TLS [48035329281](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035329281), WebSocket H2 [48035347636](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48035347636), editions [48015652940](https://github.com/justcoding121/titanium-web-proxy/actions/runs/48015652940). All 11 suite aggregates were green (closest-peer **0.40**, MITM **0.25**, editions **0.50**). macOS TCP TLS cells are *Not measured* in this suite (upstream dotnet/runtime#138774); cleartext and HTTP/3 rows were measured. gRPC and WebSocket macOS cells that remain on the page are the prior @ `4a97cb0d` numbers, called out in those section intros. The prior refresh @ `4a97cb0d` remains historical only. Reverse product rows, bodies, POST, lossy, arch, TLS cost, gRPC, both WebSocket modes, and saturation run on Windows, Linux, and macOS where the wire is not blocked. TWP MITM arms run on Linux only. `compare-editions` (CLI and Plus) runs on Linux only. `compare-spot` on pull requests to beta and stable stays on all three OS. The historical v2 MITM note below the product tables stays @ `41f4adee` because those run ids are from that fix, not this re-measure.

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

Harness details: [RpsLoadProbe](https://github.com/justcoding121/titanium-web-proxy/tree/develop/tools/RpsLoadProbe). The harness does not disable TWP safety that peers also skip, and it does not retune to pass gates ([PERF-GATES.md](https://github.com/justcoding121/titanium-web-proxy/blob/develop/tools/RpsLoadProbe/PERF-GATES.md)). MITM leaf keys are a shared RSA/ECDSA pair per `CertificateManager` (intentional RPS tradeoff).
