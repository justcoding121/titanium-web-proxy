Throughput and footprint of **Titanium** as a reverse / edge proxy and as a decrypting (**MITM**) proxy, measured on the same harness against **YARP**, **nginx**, **HAProxy**, and **Envoy** where each OS can run them.

**RPS** is requests per second (gRPC tables use **RPC/s**). Numbers are Release builds on matched GitHub-hosted runners: Windows and Linux at **4 vCPU / 16 GiB**, macOS at **`macos-15` Apple Silicon 3-core / 7 GB**. We compare products within an OS, not OS against OS, so read within one table — absolute RPS is not comparable across operating systems. *Not possible* means that product cannot run that path on that OS; *Not measured* means the path exists but no published number yet.

For pooling knobs and certificate first-visit tuning, see [Performance and pooling](Home#user-content-performance-and-pooling). Only GitHub Actions medians are published here; cool-paired local runs are for pre-CI validation and are not comparable to these tables.

## Why this comparison is fair

- Same load generator, same origin process, and the same warmup / measure windows (2s / 8s).
- **Two tiers, both published as measured.** The suite splits each mode into a headline `core` tier (concurrency 16 and 64, median of **3** repeats) and an `exotic` long tail (one repeat at c = 64). `exotic` rows are marked **◇** and carry less statistical weight than the `core` rows; they are still real measurements and are not hidden. This page's `core` rows were re-measured @ `bf0c95436`. Real-world bulk, server-sent events, headers, tunnels, and scale were measured @ `88219ad35`. Rows marked ◇ were not in that sweep and stay @ `edac0f82f`. The saturation mode keeps the full 8, 16, 32, 64 ladder.
- Every reverse arm is three OS processes: load generator + origin + proxy. Origin-direct omits the proxy; peers are never in-process with the client.
- Same runner class per table (`windows-latest` / `ubuntu-26.04` / `macos-15`). Laptop numbers are never mixed into these tables.
- Peers use equivalent TLS/ALPN and streaming-friendly settings on the same loopback shape. HAProxy and Envoy are Linux/macOS only — *Not possible* on Windows, so their columns are omitted there.
- MITM (HTTPS decryption with forged certificates) is Titanium-only; peers cannot MITM. The published MITM table is Linux only. It shows Titanium MITM overhead versus its own reverse path on the same wires.
- **Tiny keep-alive GET** (~56-byte JSON) is the industry RPS shape (same class as wrk / TechEmpower). It is also real for small JSON APIs and health checks.
- **HTTP/2 and HTTP/3** spread that concurrency across `min(concurrency, max(4 × cores, 16))` client connections, the same connection count h2load and wrk fix with `-c`. On these 4 vCPU runners that is 8, 16, 16, and 16 connections at c = 8, 16, 32, 64.
- **Same-protocol H2↔H2 / H3↔H3** on that shape is Titanium’s **best case**: with interception off, Titanium copies frames instead of decoding and re-encoding headers (peers do a full HTTP decode). Medals there are not the typical reverse-proxy job.
- **Typical reverse** is H1 TLS→H1 or H2→H1 (H1 TLS→H1c @ `bf0c95436`: Windows **16,959** vs YARP **15,586**, Linux **67,812** vs YARP **43,541**). With **larger bodies**, see [Heavier reverse](#user-content-heavier-reverse-workloads) (@ `bf0c95436`; rows marked ◇ stay @ `edac0f82f`).
- **Adaptive pools, same caps.** TWP origin pools adapt from 1 connection under low concurrency up to 4 for HTTP/2 and HTTP/3 (`MaxOriginHttp2ConnectionsPerAuthority` and `MaxOriginQuicConnectionsPerAuthority`). That is the same idea as YARP `EnableMultipleHttp2Connections = true` and the per-worker pools in Envoy, NGINX, and HAProxy. The load generator uses one handler per client connection. The MITM relay stays at one origin connection.

## What the charts measure

The managed stacks (`Titanium.Tls` and `Titanium.Quic`) are the product default. Every future RPS run, and every chart on this page, uses that default on Windows, Linux, and macOS. A platform spotcheck (`SslStream` and MsQuic) uses the probe flag `--platform-stack` with the same pool caps. Those spotchecks are a **Platform/Managed** column (platform sustain divided by managed sustain) so a platform regression is visible without doubling the full matrix. The chart renderer keeps plotting the managed TWP bars.

## How to read the tables

- Bold RPS is **sustain** (last concurrency that still met error/latency SLOs). When peak differs, it appears in the same cell as `<sub>(peak N · …)</sub>` with memory/CPU. When sustain equals peak, peak is omitted. Footnotes also include microseconds of CPU per request when CPU was sampled.
- The MiB figure sums the sampled process tree (the proxy child and its descendants; origin-direct samples the origin child). Linux uses PSS from `smaps_rollup`, and falls back to VmRSS when that file is unavailable. macOS and Windows sum Working Set. It is a level during the measure window, not a delta over an idle baseline. Microseconds of CPU per request use `sample_cpu_count` from that same row (100% is the whole machine).
- 🥇 = best among OS-possible peers on that row (highest sustain RPS; on a tie, lower memory then lower CPU%). On 64 KiB and 256 KiB rows the medal follows goodput (sustain RPS × request and response bytes). On tiny Reverse that is Titanium / nginx / YARP (plus HAProxy / Envoy on Linux/macOS). The same rule applies to heavier reverse, architecture-sensitive, TLS-cost, gRPC, and WebSocket peer tables. Gold on tiny GET is that frame-copy best case, not “Titanium is 1.7× on all reverse.” For larger-body H2→H2, see the [heavier tables](#user-content-heavier-reverse-workloads).
- **MITM** is published on Linux only (Titanium-only, no peer medal). **Lite÷Reverse** / **Full÷Reverse** = Titanium MITM sustain ÷ Titanium reverse sustain on the same Client×Origin pair — the overhead of decrypting and intercepting versus bare reverse, not versus nginx or YARP.
- *Not possible* = cannot do that path. *Not measured* = path exists but no published number yet. When every row would be *Not possible* for a peer, that column is omitted and a note above the table explains why.
- **◇** marks an `exotic`-tier row: one repeat at c=64, not the median of 3 `core` repeats. Read those cells as directional evidence and prefer the ratio columns over absolute RPS.

## Contents

- [Why this comparison is fair](#user-content-why-this-comparison-is-fair)
- [What the charts measure](#user-content-what-the-charts-measure)
- [How to read the tables](#user-content-how-to-read-the-tables)
- [Measurement environment](#user-content-measurement-environment)
    - [Windows (GitHub-hosted `windows-latest`)](#user-content-windows-github-hosted-windows-latest)
    - [Linux (GitHub-hosted `ubuntu-26.04`)](#user-content-linux-github-hosted-ubuntu-2604)
    - [macOS (GitHub-hosted `macos-15`, Apple Silicon)](#user-content-macos-github-hosted-macos-15-apple-silicon)
    - [Saturation control](#user-content-saturation-control)
- [Windows — reverse-proxy peer comparison](#user-content-windows--reverse-proxy-peer-comparison)
- [Linux — reverse-proxy peer comparison](#user-content-linux--reverse-proxy-peer-comparison)
- [macOS — reverse-proxy peer comparison](#user-content-macos--reverse-proxy-peer-comparison)
- [Editions (CLI / Plus / Intercept)](#user-content-editions-cli--plus--intercept)
- [Heavier reverse workloads](#user-content-heavier-reverse-workloads)
- [Unary gRPC (H2 TLS)](#user-content-unary-grpc-h2-tls)
- [Unary gRPC (H2 TLS → h2c)](#user-content-unary-grpc-h2-tls--h2c)
- [WebSocket (H1 TLS → H1 TLS)](#user-content-websocket-h1-tls--h1-tls)
- [WebSocket (H2 TLS 8441 → H1)](#user-content-websocket-h2-tls-8441--h1)
- [Real-world workloads](#user-content-real-world-workloads)
    - [Bulk transfer](#user-content-bulk-transfer)
    - [Server-sent events](#user-content-server-sent-events)
    - [Large headers](#user-content-large-headers)
    - [Tunnels](#user-content-tunnels)
    - [Connection scale](#user-content-connection-scale)
- [Other measurements](#user-content-other-measurements)
- [Raising limits on large hosts](#user-content-raising-limits-on-large-hosts)
- [Maintainer notes](#user-content-maintainer-notes)

## Measurement environment

All three OS use public-repo GitHub-hosted runners: **Windows / Linux** at **4 vCPU / 16 GiB / 14 GB SSD**, **macOS** at **`macos-15` Apple Silicon (M1) 3-core / 7 GB** (pinned, not `macos-latest`). macOS is Apple Silicon because that is what Mac users run today; the runner sizes differ, which is fine because we compare products within an OS. Same harness knobs: warmup 2s / measure 8s. The headline `core` tier ramps 16 and 64 with a median of **3** repeats; the `exotic` tail takes a single repeat at c = 64 and is marked **◇**; the saturation mode keeps 8, 16, 32, 64. Prefer Titanium÷YARP / Titanium÷nginx ratios over absolute RPS.

HTTP/2 and HTTP/3 open `min(concurrency, max(4 × cores, 16))` client connections, one `SocketsHttpHandler` each. On the 4 vCPU runners that is 8, 16, 16, and 16 connections at c = 8, 16, 32, 64. HTTP/1 stays one connection per in-flight request. The generator is in-process .NET `SocketsHttpHandler` on the same machine as the origin and the proxy. Client, origin, and proxy share those cores, so the proxy's CPU share stays below a full box.

nginx TCP and TLS `listen` lines use `reuseport`. Linux and Windows keep `worker_processes auto`. macOS stays `worker_processes 1`. HAProxy `nbthread` and Envoy `--concurrency` stay at the processor count.

Large-body flow control is the same class on every peer: nginx `http2_chunk_size 16k`; HAProxy `tune.bufsize 65536` and `tune.h2.initial-window-size 65536`; Envoy stream window 65535 bytes and connection window 1 MiB. Titanium's defaults stay a 65535-byte connection window and a 16384-byte max frame.

Cells for 64 KiB and 256 KiB bodies include goodput (MiB/s) and microseconds of CPU per request. Those rows are ranked on goodput. Smaller bodies stay ranked on RPS.

On the Linux H2 TLS→H1 plain row at c=64 (16 connections, @ `bf0c95436`), proxy CPU was about **44%** for nginx, **46%** for HAProxy, and **60%** for Envoy. Windows nginx on the same H2 client shape stayed near **25%** (one core). That measured shape is the one published here.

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

Calibration for the shared 4 vCPU loopback shape: how close client + origin are to saturated before ranking reverse peers. Tiny keep-alive GET. Median of **3** repeats @ `bf0c95436` — [49282581808](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49282581808). Warmup 2s / measure 8s; concurrency 8, 16, 32, 64. Block A **% of origin-HttpClient** uses median **peak** RPS. Blocks B/C use peer÷YARP / ÷nginx on median peak (not % of H1 origin). **RPS cells** embed median memory / CPU for the **proxy child** plus its **full descendant tree** (serve-proxy → nginx master → workers); origin-direct samples the **origin** child. Linux memory is PSS from `smaps_rollup` (VmRSS when that file is unavailable); macOS and Windows sum Working Set. Product matrices below use matched `dotnet-httpclient` only (not bombardier).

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
| origin-direct | dotnet-httpclient | **43,812**<br><sub>(57 MiB / 47.5% CPU · 43.3 µs CPU/req)</sub> | **100.0%** |
| origin-direct-bombardier | bombardier | **36,171**<br><sub>(58 MiB / 25.3% CPU · 28.0 µs CPU/req)</sub> | **82.6%** |
| bare-reverse-http1 | dotnet-httpclient | **21,175**<br><sub>(57 MiB / 46.2% CPU · 87.3 µs CPU/req)</sub> | **48.3%** |
| nginx-reverse-http1 | dotnet-httpclient | **15,726**<br><sub>(128 MiB / 24.6% CPU · 62.6 µs CPU/req)</sub> | **35.9%** |
| yarp-reverse-http1 | dotnet-httpclient | **18,702**<br><sub>(93 MiB / 51.3% CPU · 109.7 µs CPU/req)</sub> | **42.7%** |
| twp-reverse-http1 | dotnet-httpclient | 🥇 **23,515**<br><sub>(69 MiB / 42.4% CPU · 72.1 µs CPU/req)</sub> | **53.7%** |

**Linux** (`ubuntu-26.04`)

| Arm | Generator | RPS | % of origin-HttpClient |
|---|---|---:|---:|
| origin-direct | dotnet-httpclient | **98,722**<br><sub>(49 MiB / 40.3% CPU · 16.3 µs CPU/req)</sub> | **100.0%** |
| origin-direct-bombardier | bombardier | **73,568**<br><sub>(49 MiB / 30.5% CPU · 16.6 µs CPU/req)</sub> | **74.5%** |
| bare-reverse-http1 | dotnet-httpclient | **42,017**<br><sub>(42 MiB / 36.6% CPU · 34.9 µs CPU/req)</sub> | **42.6%** |
| nginx-reverse-http1 | dotnet-httpclient | 🥇 **67,209**<br><sub>(33 MiB / 37.2% CPU · 22.2 µs CPU/req)</sub> | **68.1%** |
| yarp-reverse-http1 | dotnet-httpclient | **43,746**<br><sub>(81 MiB / 39.0% CPU · 35.7 µs CPU/req)</sub> | **44.3%** |
| twp-reverse-http1 | dotnet-httpclient | **56,678**<br><sub>(53 MiB / 38.7% CPU · 27.3 µs CPU/req)</sub> | **57.4%** |

**macOS** (`macos-15`, Apple Silicon)

| Arm | Generator | RPS | % of origin-HttpClient |
|---|---|---:|---:|
| origin-direct | dotnet-httpclient | **108,878**<br><sub>(92 MiB / 39.1% CPU · 10.8 µs CPU/req)</sub> | **100.0%** |
| origin-direct-bombardier | bombardier | **62,273**<br><sub>(92 MiB / 30.6% CPU · 14.7 µs CPU/req)</sub> | **57.2%** |
| bare-reverse-http1 | dotnet-httpclient | **59,546**<br><sub>(79 MiB / 26.9% CPU · 13.5 µs CPU/req)</sub> | **54.7%** |
| nginx-reverse-http1 | dotnet-httpclient | **66,801**<br><sub>(69 MiB / 26.6% CPU · 11.9 µs CPU/req)</sub> | **61.4%** |
| yarp-reverse-http1 | dotnet-httpclient | **35,809**<br><sub>(144 MiB / 35.4% CPU · 29.7 µs CPU/req)</sub> | **32.9%** |
| twp-reverse-http1 | dotnet-httpclient | 🥇 **70,954**<br><sub>(96 MiB / 26.6% CPU · 11.2 µs CPU/req)</sub> | **65.2%** |

On this macOS run `origin-direct` was **39.1%** CPU, so the % of origin-HttpClient column is not a ceiling when that CPU is near idle. Rank those Mac peers by RPS.

Reverse peers on Block A @ `bf0c95436`: Windows TWP is **53.7%** of origin-direct and Linux TWP is **57.4%**. Prefer the **%** column over absolute RPS across runs. Bare and origin-direct are controls (not medal peers).

#### Block B — H2 TLS→H1

Peer ratios (÷YARP / ÷nginx) on median peak; **RPS cells** embed `(MiB / CPU%)`.

**Windows** (`windows-latest`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | **9,439**<br><sub>(145 MiB / 24.7% CPU · 104.7 µs CPU/req)</sub> | **0.38×** | **1.00×** |
| yarp-reverse-http2 | dotnet-httpclient | **24,552**<br><sub>(110 MiB / 49.2% CPU · 80.2 µs CPU/req)</sub> | **1.00×** | **2.60×** |
| twp-reverse-http2-cleartext | dotnet-httpclient | 🥇 **29,186**<br><sub>(104 MiB / 45.0% CPU · 61.6 µs CPU/req)</sub> | **1.19×** | **3.09×** |

**Linux** (`ubuntu-26.04`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | **52,530**<br><sub>(41 MiB / 40.8% CPU · 31.1 µs CPU/req)</sub> | **1.14×** | **1.00×** |
| yarp-reverse-http2 | dotnet-httpclient | **46,043**<br><sub>(91 MiB / 38.8% CPU · 33.7 µs CPU/req)</sub> | **1.00×** | **0.88×** |
| twp-reverse-http2-cleartext | dotnet-httpclient | 🥇 **56,651**<br><sub>(104 MiB / 37.5% CPU · 26.5 µs CPU/req)</sub> | **1.23×** | **1.08×** |

**macOS** (`macos-15`, Apple Silicon)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | **19,927**<br><sub>(85 MiB / 15.2% CPU · 22.8 µs CPU/req)</sub> | — | **1.00×** |
| yarp-reverse-http2 | dotnet-httpclient | **7,899**<br><sub>(142 MiB / 28.5% CPU · 108.2 µs CPU/req)</sub> | — | **0.00×** |
| twp-reverse-http2-cleartext | dotnet-httpclient | 🥇 **22,748**<br><sub>(158 MiB / 16.6% CPU · 21.9 µs CPU/req)</sub> | — | **1.14×** |
#### Block C — H3→H1

Same layout as Block B. Requires QuicListener. nginx needs `http_v3_module` (Windows nginx has no QUIC). HAProxy needs `USE_QUIC` (GHA Linux/macOS require it). Envoy 1.20+ includes HTTP/3.

Medals are nginx / YARP / Titanium only, from the same run as Blocks A and B ([49080340085](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49080340085)).

**Windows** (`windows-latest`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http3-cleartext | dotnet-httpclient | *Not possible (no QUIC)* | — | — |
| yarp-reverse-http3-cleartext | dotnet-httpclient | **6,715**<br><sub>(158 MiB / 49.6% CPU · 295.6 µs CPU/req)</sub> | **1.00×** | — |
| twp-reverse-http3-cleartext | dotnet-httpclient | 🥇 **13,144**<br><sub>(113 MiB / 40.9% CPU · 124.6 µs CPU/req)</sub> | **1.96×** | — |

**Linux** (`ubuntu-26.04`)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http3-cleartext | dotnet-httpclient | 🥇 **46,216**<br><sub>(44 MiB / 28.8% CPU · 24.9 µs CPU/req)</sub> | **1.84×** | **1.00×** |
| yarp-reverse-http3-cleartext | dotnet-httpclient | **25,153**<br><sub>(159 MiB / 43.6% CPU · 69.3 µs CPU/req)</sub> | **1.00×** | **0.54×** |
| twp-reverse-http3-cleartext | dotnet-httpclient | **36,409**<br><sub>(105 MiB / 32.8% CPU · 36.1 µs CPU/req)</sub> | **1.45×** | **0.79×** |

**macOS** (`macos-15`, Apple Silicon)

| Arm | Generator | RPS | ÷YARP | ÷nginx |
|---|---|---:|---:|---:|
| nginx-reverse-http3-cleartext | dotnet-httpclient | 🥇 **21,304**<br><sub>(89 MiB / 14.1% CPU · 19.9 µs CPU/req)</sub> | **1.28×** | **1.00×** |
| yarp-reverse-http3-cleartext | dotnet-httpclient | **16,628**<br><sub>(197 MiB / 30.9% CPU · 55.8 µs CPU/req)</sub> | **1.00×** | **0.78×** |
| twp-reverse-http3-cleartext | dotnet-httpclient | **20,076**<br><sub>(143 MiB / 21.5% CPU · 32.1 µs CPU/req)</sub> | **1.21×** | **0.94×** |

## Windows — reverse-proxy peer comparison

Client / origin: HTTP version and whether TLS is used (`plain` = cleartext, `TLS` = encrypted, `QUIC` = HTTP/3).

### Reverse

Median of **3 repeats** on `windows-latest` (4 vCPU / 16 GiB). Bare reverse 5×5 @ `bf0c95436` — `compare-product` [49271856704](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271856704). Warmup 2s / measure 8s; tier `core` runs concurrency 16 and 64 (median of 3); tier `exotic` rows (marked ◇) were not re-measured in this sweep and stay @ `edac0f82f` (one repeat at c=64). Prefer TWP÷peer ratios over absolute RPS. **RPS cells** include median memory / CPU at the peak-RPS step as `<br><sub>(MiB / CPU%)</sub>` (Linux PSS; macOS and Windows Working Set). nginx terminate peers use `keepalive 256` + streaming buffers. **HAProxy / Envoy are Linux-only peers** (no official Windows port). Cool-paired laptop numbers are for pre-CI validation only and are not published. Product 5×5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) — see [Why this comparison is fair](#user-content-why-this-comparison-is-fair).

**Load generators:** Reverse inbound H3 arms use **`dotnet-httpclient`** (`http_version=3.0`, `RequestVersionExact`). nginx/Windows is same-OS only (no QUIC). HAProxy/Envoy are Linux-only terminate peers.

| Client | Origin | TWP | nginx | YARP |
|---|---|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | 🥇 **23,112**<br><sub>(71 MiB / 44% CPU · 76.1 µs CPU/req)</sub> | **15,728**<br><sub>(129 MiB / 24.7% CPU · 62.9 µs CPU/req)</sub> | **18,761**<br><sub>(90 MiB / 51.3% CPU · 109.3 µs CPU/req)</sub> |
| HTTP/1 · plain ◇ | HTTP/1 · TLS | **21,195**<br><sub>(85 MiB / 30.5% CPU · 57.5 µs CPU/req)</sub> | 🥇 **21,403**<br><sub>(140 MiB / 24.7% CPU · 46.2 µs CPU/req)</sub> | **16,218**<br><sub>(101 MiB / 44.9% CPU · 110.8 µs CPU/req)</sub> |
| HTTP/1 · plain ◇ | HTTP/2 · plain | 🥇 **31,417**<br><sub>(87 MiB / 34.9% CPU · 44.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **26,169**<br><sub>(110 MiB / 52% CPU · 79.5 µs CPU/req)</sub> |
| HTTP/1 · plain ◇ | HTTP/2 · TLS | **35,380**<br><sub>(115 MiB / 34.8% CPU · 39.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **38,251**<br><sub>(111 MiB / 60.5% CPU · 63.2 µs CPU/req)</sub> |
| HTTP/1 · plain ◇ | HTTP/3 · QUIC | 🥇 **11,900**<br><sub>(99 MiB / 38.2% CPU · 128.3 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **6,732**<br><sub>(112 MiB / 46.6% CPU · 276.9 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · plain | 🥇 **16,959**<br><sub>(89 MiB / 36.3% CPU · 85.7 µs CPU/req)</sub> | **10,137**<br><sub>(145 MiB / 24.5% CPU · 96.5 µs CPU/req)</sub> | **15,586**<br><sub>(113 MiB / 50.2% CPU · 128.8 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · TLS | 🥇 **25,433**<br><sub>(92 MiB / 41.8% CPU · 65.7 µs CPU/req)</sub> | **14,458**<br><sub>(147 MiB / 24.6% CPU · 68.1 µs CPU/req)</sub> | **21,849**<br><sub>(111 MiB / 49.9% CPU · 91.4 µs CPU/req)</sub> |
| HTTP/1 · TLS ◇ | HTTP/2 · plain | 🥇 **18,569**<br><sub>(114 MiB / 24% CPU · 51.8 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **17,870**<br><sub>(116 MiB / 51.3% CPU · 114.8 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/2 · TLS | 🥇 **45,027**<br><sub>(142 MiB / 50% CPU · 44.5 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **40,192**<br><sub>(114 MiB / 55.2% CPU · 54.9 µs CPU/req)</sub> |
| HTTP/1 · TLS ◇ | HTTP/3 · QUIC | 🥇 **12,396**<br><sub>(117 MiB / 39.1% CPU · 126.1 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **8,740**<br><sub>(115 MiB / 54.9% CPU · 251.2 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **65,094**<br><sub>(98 MiB / 45.8% CPU · 28.2 µs CPU/req)</sub> | **25,274**<br><sub>(131 MiB / 24.8% CPU · 39.3 µs CPU/req)</sub> | **57,118**<br><sub>(98 MiB / 49.4% CPU · 34.6 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/1 · TLS | 🥇 **40,422**<br><sub>(122 MiB / 41.5% CPU · 41.0 µs CPU/req)</sub> | **18,795**<br><sub>(141 MiB / 24.6% CPU · 52.3 µs CPU/req)</sub> | **28,309**<br><sub>(108 MiB / 54.8% CPU · 77.4 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/2 · plain | 🥇 **69,213**<br><sub>(102 MiB / 35.1% CPU · 20.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **43,354**<br><sub>(101 MiB / 58.5% CPU · 54.0 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/2 · TLS | 🥇 **86,460**<br><sub>(112 MiB / 37.9% CPU · 17.5 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **56,152**<br><sub>(118 MiB / 52.5% CPU · 37.4 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/3 · QUIC | 🥇 **19,792**<br><sub>(132 MiB / 54.8% CPU · 110.8 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **15,689**<br><sub>(119 MiB / 62.6% CPU · 159.5 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | 🥇 **65,557**<br><sub>(114 MiB / 44.8% CPU · 27.3 µs CPU/req)</sub> | **26,996**<br><sub>(146 MiB / 24.9% CPU · 36.8 µs CPU/req)</sub> | **57,445**<br><sub>(111 MiB / 48.6% CPU · 33.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · TLS | 🥇 **57,877**<br><sub>(122 MiB / 45.3% CPU · 31.3 µs CPU/req)</sub> | **21,787**<br><sub>(148 MiB / 24.8% CPU · 45.6 µs CPU/req)</sub> | **52,083**<br><sub>(116 MiB / 48.8% CPU · 37.5 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | 🥇 **59,619**<br><sub>(113 MiB / 34.4% CPU · 23.1 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **45,128**<br><sub>(114 MiB / 51.4% CPU · 45.6 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **34,153**<br><sub>(113 MiB / 27.8% CPU · 32.6 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **24,969**<br><sub>(115 MiB / 34.4% CPU · 55.1 µs CPU/req)</sub> |
| HTTP/2 · TLS ◇ | HTTP/3 · QUIC | 🥇 **24,217**<br><sub>(143 MiB / 58.5% CPU · 96.7 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **19,312**<br><sub>(121 MiB / 62.9% CPU · 130.4 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **21,130**<br><sub>(106 MiB / 42.1% CPU · 79.7 µs CPU/req)</sub> | *Not possible (no QUIC)* | **11,296**<br><sub>(153 MiB / 50% CPU · 177.2 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **19,539**<br><sub>(97 MiB / 40.3% CPU · 82.5 µs CPU/req)</sub> | *Not possible (no QUIC)* | **10,426**<br><sub>(165 MiB / 51.1% CPU · 196.2 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/2 · plain | 🥇 **24,160**<br><sub>(123 MiB / 53.9% CPU · 89.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **7,972**<br><sub>(155 MiB / 61% CPU · 306.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **32,375**<br><sub>(123 MiB / 43.4% CPU · 53.6 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **13,358**<br><sub>(161 MiB / 51.5% CPU · 154.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/3 · QUIC | 🥇 **27,394**<br><sub>(114 MiB / 43.2% CPU · 63.1 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | **15,164**<br><sub>(163 MiB / 50.2% CPU · 132.5 µs CPU/req)</sub> |

## Linux — reverse-proxy peer comparison

### Reverse

Median of **3 repeats** on `ubuntu-26.04` (4 vCPU / 16 GiB). Bare reverse 5×5 @ `bf0c95436` — `compare-product` [49271856704](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271856704). Warmup 2s / measure 8s; tier `core` runs concurrency 16 and 64 (median of 3); tier `exotic` rows (marked ◇) were not re-measured in this sweep and stay @ `edac0f82f` (one repeat at c=64). **Linux nginx is the authoritative nginx baseline.** HAProxy (3.2 `USE_QUIC`) and Envoy (GitHub release, HTTP/3 compiled in) run on the same loopback shape as nginx/YARP. nginx terminate peers use `keepalive 256` + streaming buffers. The RPS workflow installs nginx.org mainline (`http_v3_module`), a QUIC-enabled HAProxy, Envoy, and `libmsquic`. Prefer ratios over absolute RPS. Product 5×5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) — see [Why this comparison is fair](#user-content-why-this-comparison-is-fair).

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | **60,665**<br><sub>(55 MiB / 37.4% CPU · 24.7 µs CPU/req)</sub> | 🥇 **71,123**<br><sub>(33 MiB / 34.5% CPU · 19.4 µs CPU/req)</sub> | **61,255**<br><sub>(35 MiB / 39.7% CPU · 25.9 µs CPU/req)</sub> | **36,389**<br><sub>(80 MiB / 57.4% CPU · 63.1 µs CPU/req)</sub> | **42,064**<br><sub>(75 MiB / 42.7% CPU · 40.6 µs CPU/req)</sub> |
| HTTP/1 · plain ◇ | HTTP/1 · TLS | **35,811**<br><sub>(77 MiB / 27.8% CPU · 31.0 µs CPU/req)</sub> | 🥇 **59,376**<br><sub>(38 MiB / 37% CPU · 24.9 µs CPU/req)</sub> | **48,458**<br><sub>(39 MiB / 36.4% CPU · 30.1 µs CPU/req)</sub> | **38,049**<br><sub>(81 MiB / 44.1% CPU · 46.4 µs CPU/req)</sub> | **33,821**<br><sub>(82 MiB / 46.9% CPU · 55.5 µs CPU/req)</sub> |
| HTTP/1 · plain ◇ | HTTP/2 · plain | **23,483**<br><sub>(72 MiB / 32.7% CPU · 55.6 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **23,939**<br><sub>(36 MiB / 37.8% CPU · 63.2 µs CPU/req)</sub> | **18,558**<br><sub>(80 MiB / 50.9% CPU · 109.7 µs CPU/req)</sub> | **18,326**<br><sub>(88 MiB / 48% CPU · 104.9 µs CPU/req)</sub> |
| HTTP/1 · plain ◇ | HTTP/2 · TLS | **37,655**<br><sub>(104 MiB / 30.2% CPU · 32.1 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **59,299**<br><sub>(40 MiB / 31.9% CPU · 21.5 µs CPU/req)</sub> | **36,182**<br><sub>(80 MiB / 46.1% CPU · 50.9 µs CPU/req)</sub> | **35,845**<br><sub>(95 MiB / 50.5% CPU · 56.4 µs CPU/req)</sub> |
| HTTP/1 · plain ◇ | HTTP/3 · QUIC | 🥇 **10,913**<br><sub>(89 MiB / 43% CPU · 157.6 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **10,147**<br><sub>(83 MiB / 55.4% CPU · 218.5 µs CPU/req)</sub> | **9,868**<br><sub>(96 MiB / 50.1% CPU · 203.2 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · plain | **67,812**<br><sub>(64 MiB / 38.4% CPU · 22.7 µs CPU/req)</sub> | 🥇 **77,262**<br><sub>(42 MiB / 35.2% CPU · 18.2 µs CPU/req)</sub> | **68,666**<br><sub>(49 MiB / 40% CPU · 23.3 µs CPU/req)</sub> | **40,580**<br><sub>(85 MiB / 54.8% CPU · 54.1 µs CPU/req)</sub> | **43,541**<br><sub>(91 MiB / 44.2% CPU · 40.6 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · TLS | **49,298**<br><sub>(67 MiB / 38.1% CPU · 30.9 µs CPU/req)</sub> | 🥇 **53,856**<br><sub>(45 MiB / 38.8% CPU · 28.8 µs CPU/req)</sub> | **47,645**<br><sub>(50 MiB / 41.8% CPU · 35.1 µs CPU/req)</sub> | **39,886**<br><sub>(85 MiB / 48.6% CPU · 48.7 µs CPU/req)</sub> | **37,257**<br><sub>(98 MiB / 40.7% CPU · 43.7 µs CPU/req)</sub> |
| HTTP/1 · TLS ◇ | HTTP/2 · plain | **15,428**<br><sub>(101 MiB / 30.2% CPU · 78.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **18,168**<br><sub>(48 MiB / 37.6% CPU · 82.9 µs CPU/req)</sub> | **16,603**<br><sub>(85 MiB / 53.5% CPU · 128.8 µs CPU/req)</sub> | **10,441**<br><sub>(115 MiB / 52.8% CPU · 202.4 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/2 · TLS | 🥇 **43,724**<br><sub>(111 MiB / 39.7% CPU · 36.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **38,242**<br><sub>(49 MiB / 45.6% CPU · 47.7 µs CPU/req)</sub> | **28,483**<br><sub>(85 MiB / 57.6% CPU · 80.9 µs CPU/req)</sub> | **35,082**<br><sub>(102 MiB / 43.1% CPU · 49.2 µs CPU/req)</sub> |
| HTTP/1 · TLS ◇ | HTTP/3 · QUIC | **13,562**<br><sub>(95 MiB / 38.8% CPU · 114.3 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | 🥇 **14,543**<br><sub>(87 MiB / 46.5% CPU · 127.8 µs CPU/req)</sub> | **11,770**<br><sub>(111 MiB / 53.4% CPU · 181.4 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | **65,876**<br><sub>(98 MiB / 38.4% CPU · 23.3 µs CPU/req)</sub> | **67,696**<br><sub>(34 MiB / 36.8% CPU · 21.8 µs CPU/req)</sub> | 🥇 **70,328**<br><sub>(36 MiB / 35.3% CPU · 20.1 µs CPU/req)</sub> | **41,852**<br><sub>(80 MiB / 55% CPU · 52.6 µs CPU/req)</sub> | **47,914**<br><sub>(79 MiB / 41.1% CPU · 34.3 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/1 · TLS | 🥇 **51,661**<br><sub>(101 MiB / 34.1% CPU · 26.4 µs CPU/req)</sub> | **46,453**<br><sub>(39 MiB / 43.1% CPU · 37.1 µs CPU/req)</sub> | **49,470**<br><sub>(39 MiB / 36.5% CPU · 29.6 µs CPU/req)</sub> | **43,315**<br><sub>(81 MiB / 47.9% CPU · 44.3 µs CPU/req)</sub> | **35,530**<br><sub>(86 MiB / 48.8% CPU · 55.0 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/2 · plain | 🥇 **53,483**<br><sub>(72 MiB / 31.3% CPU · 23.4 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **35,896**<br><sub>(36 MiB / 41.5% CPU · 46.2 µs CPU/req)</sub> | **23,933**<br><sub>(79 MiB / 60.1% CPU · 100.5 µs CPU/req)</sub> | **25,018**<br><sub>(88 MiB / 57.7% CPU · 92.3 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/2 · TLS | 🥇 **71,380**<br><sub>(82 MiB / 31.2% CPU · 17.5 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **58,936**<br><sub>(40 MiB / 31.3% CPU · 21.3 µs CPU/req)</sub> | **41,771**<br><sub>(79 MiB / 48.4% CPU · 46.4 µs CPU/req)</sub> | **36,538**<br><sub>(87 MiB / 51% CPU · 55.8 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/3 · QUIC | **14,537**<br><sub>(115 MiB / 56.5% CPU · 155.4 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **10,228**<br><sub>(82 MiB / 55.8% CPU · 218.3 µs CPU/req)</sub> | 🥇 **14,969**<br><sub>(104 MiB / 54.8% CPU · 146.3 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | 🥇 **34,613**<br><sub>(89 MiB / 37.2% CPU · 43.0 µs CPU/req)</sub> | **28,927**<br><sub>(40 MiB / 44.4% CPU · 61.4 µs CPU/req)</sub> | **30,876**<br><sub>(46 MiB / 45.5% CPU · 58.9 µs CPU/req)</sub> | **18,974**<br><sub>(86 MiB / 60.3% CPU · 127.1 µs CPU/req)</sub> | **25,993**<br><sub>(89 MiB / 46.7% CPU · 71.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · TLS | 🥇 **29,054**<br><sub>(86 MiB / 34.9% CPU · 48.0 µs CPU/req)</sub> | **22,990**<br><sub>(44 MiB / 43.5% CPU · 75.7 µs CPU/req)</sub> | **25,395**<br><sub>(48 MiB / 44% CPU · 69.3 µs CPU/req)</sub> | **17,013**<br><sub>(86 MiB / 60% CPU · 141.0 µs CPU/req)</sub> | **21,173**<br><sub>(94 MiB / 46.7% CPU · 88.2 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | 🥇 **67,609**<br><sub>(105 MiB / 33.7% CPU · 19.9 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **45,330**<br><sub>(47 MiB / 38.4% CPU · 33.9 µs CPU/req)</sub> | **36,490**<br><sub>(84 MiB / 54.6% CPU · 59.8 µs CPU/req)</sub> | **44,369**<br><sub>(99 MiB / 42.8% CPU · 38.6 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **55,010**<br><sub>(101 MiB / 30.5% CPU · 22.2 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **37,706**<br><sub>(47 MiB / 40.2% CPU · 42.6 µs CPU/req)</sub> | **27,502**<br><sub>(84 MiB / 57.4% CPU · 83.5 µs CPU/req)</sub> | **35,279**<br><sub>(97 MiB / 41.1% CPU · 46.6 µs CPU/req)</sub> |
| HTTP/2 · TLS ◇ | HTTP/3 · QUIC | 🥇 **14,408**<br><sub>(126 MiB / 52.7% CPU · 146.3 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **9,531**<br><sub>(87 MiB / 52.4% CPU · 219.8 µs CPU/req)</sub> | **12,865**<br><sub>(100 MiB / 59.2% CPU · 183.9 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | **38,127**<br><sub>(86 MiB / 33.1% CPU · 34.8 µs CPU/req)</sub> | **45,742**<br><sub>(43 MiB / 28.4% CPU · 24.9 µs CPU/req)</sub> | 🥇 **46,194**<br><sub>(51 MiB / 32.7% CPU · 28.3 µs CPU/req)</sub> | **22,436**<br><sub>(91 MiB / 50.9% CPU · 90.8 µs CPU/req)</sub> | **25,144**<br><sub>(145 MiB / 43.3% CPU · 68.9 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | **26,919**<br><sub>(76 MiB / 33.2% CPU · 49.4 µs CPU/req)</sub> | **28,956**<br><sub>(47 MiB / 32.2% CPU · 44.5 µs CPU/req)</sub> | 🥇 **29,221**<br><sub>(54 MiB / 34.7% CPU · 47.5 µs CPU/req)</sub> | **11,980**<br><sub>(91 MiB / 55.8% CPU · 186.4 µs CPU/req)</sub> | **16,595**<br><sub>(145 MiB / 47.7% CPU · 115.0 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/2 · plain | **22,196**<br><sub>(98 MiB / 48.3% CPU · 87.0 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **32,261**<br><sub>(51 MiB / 26% CPU · 32.3 µs CPU/req)</sub> | **16,947**<br><sub>(90 MiB / 52.6% CPU · 124.2 µs CPU/req)</sub> | **14,644**<br><sub>(145 MiB / 58.7% CPU · 160.2 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | **39,250**<br><sub>(103 MiB / 34.5% CPU · 35.2 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **44,230**<br><sub>(52 MiB / 32.9% CPU · 29.7 µs CPU/req)</sub> | **25,336**<br><sub>(91 MiB / 47.8% CPU · 75.5 µs CPU/req)</sub> | **28,583**<br><sub>(144 MiB / 42.1% CPU · 58.9 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/3 · QUIC | 🥇 **13,724**<br><sub>(94 MiB / 36.9% CPU · 107.5 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **4,841**<br><sub>(90 MiB / 52% CPU · 429.9 µs CPU/req)</sub> | **10,651**<br><sub>(145 MiB / 46.2% CPU · 173.4 µs CPU/req)</sub> |

### MITM (TWP only)

Same Client×Origin wires with interception on (`compare-product` [49271856704](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271856704)). **Lite** = no-op handlers (unchanged-lite finish). **Full** = append-only header mutation (harness: one probe header each way; product: generic append-only relay via `MitmCompressedRelayHelper`). nginx/HAProxy/Envoy/YARP cannot MITM. **Lite÷Reverse** / **Full÷Reverse** vs bare reverse (**same job / comparison-group shard**). Completion gate: Lite ≥ **0.25×** and Full ≥ **0.25×** reverse sustain @ c=64 (median of 3 GHA runs); reverse TWP ÷ closest peer ≥ **0.40×**.

**v1 append-only relay (2026-08-27):** Pre-fix H2→H2 Full÷Reverse was **0.13–0.16×** ([32960766249](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32960766249)). Post-fix @ `df172718`: H2 plain→H2 plain Full **0.77–0.79×**, H3→H1 Full **0.91–0.93×**, all MITM arms ≥ **0.70×** on median of [33041445371](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33041445371), [33055267086](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33055267086), [33055272140](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33055272140).

**v2 drop-only + non-unique append (2026-08-27):** `MitmStaticRebuildHelper` rebuilds static HPACK/QPACK after 1–4 unique header drops; trailing non-unique appends stay on compressed relay. @ `41f4adee`: all MITM arms ≥ **0.70×** on GHA median ([33087088466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466), [33087091622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622), [33105885748](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33105885748) Linux; [33087085235](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087085235), [33087088466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466), [33087091622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622) Windows). H2 plain→H2 plain Full **0.77–0.79×** (Win) / **0.78×** (Lin).

| Client | Origin | Lite sustain | Full sustain | Lite÷Reverse | Full÷Reverse |
|---|---|---:|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | **50,972**<br><sub>(69 MiB / 44.3% CPU · 34.7 µs CPU/req)</sub> | **51,392**<br><sub>(71 MiB / 43.5% CPU · 33.9 µs CPU/req)</sub> | **0.84×** | **0.85×** |
| HTTP/1 · TLS | HTTP/1 · plain | **58,544**<br><sub>(89 MiB / 43.1% CPU · 29.5 µs CPU/req)</sub> | **58,198**<br><sub>(85 MiB / 42.2% CPU · 29.0 µs CPU/req)</sub> | **0.86×** | **0.86×** |
| HTTP/1 · TLS | HTTP/1 · TLS | **46,164**<br><sub>(83 MiB / 40.9% CPU · 35.5 µs CPU/req)</sub> | **44,260**<br><sub>(86 MiB / 39.7% CPU · 35.9 µs CPU/req)</sub> | **0.94×** | **0.9×** |
| HTTP/1 · TLS | HTTP/2 · TLS | **40,054**<br><sub>(119 MiB / 43.3% CPU · 43.3 µs CPU/req)</sub> | **38,885**<br><sub>(117 MiB / 43.6% CPU · 44.8 µs CPU/req)</sub> | **0.92×** | **0.89×** |
| HTTP/2 · plain | HTTP/1 · plain | **51,595**<br><sub>(114 MiB / 47.2% CPU · 36.6 µs CPU/req)</sub> | **50,956**<br><sub>(103 MiB / 47.7% CPU · 37.4 µs CPU/req)</sub> | **0.78×** | **0.77×** |
| HTTP/2 · TLS | HTTP/1 · plain | **29,401**<br><sub>(119 MiB / 45.7% CPU · 62.2 µs CPU/req)</sub> | **28,498**<br><sub>(123 MiB / 45.8% CPU · 64.3 µs CPU/req)</sub> | **0.85×** | **0.82×** |
| HTTP/2 · TLS | HTTP/1 · TLS | **25,157**<br><sub>(130 MiB / 42.6% CPU · 67.7 µs CPU/req)</sub> | **24,467**<br><sub>(131 MiB / 42.9% CPU · 70.2 µs CPU/req)</sub> | **0.87×** | **0.84×** |
| HTTP/2 · TLS | HTTP/2 · plain | **58,539**<br><sub>(117 MiB / 38% CPU · 26.0 µs CPU/req)</sub> | **56,349**<br><sub>(112 MiB / 37.9% CPU · 26.9 µs CPU/req)</sub> | **0.87×** | **0.83×** |
| HTTP/2 · TLS | HTTP/2 · TLS | **45,904**<br><sub>(121 MiB / 37.3% CPU · 32.5 µs CPU/req)</sub> | **44,232**<br><sub>(123 MiB / 36.7% CPU · 33.2 µs CPU/req)</sub> | **0.83×** | **0.8×** |
| HTTP/3 · QUIC | HTTP/1 · plain | **35,630**<br><sub>(98 MiB / 36.7% CPU · 41.2 µs CPU/req)</sub> | **35,227**<br><sub>(98 MiB / 36.3% CPU · 41.2 µs CPU/req)</sub> | **0.93×** | **0.92×** |
| HTTP/3 · QUIC | HTTP/1 · TLS | **23,802**<br><sub>(113 MiB / 37.2% CPU · 62.6 µs CPU/req)</sub> | **23,030**<br><sub>(109 MiB / 37.2% CPU · 64.6 µs CPU/req)</sub> | **0.88×** | **0.86×** |
| HTTP/3 · QUIC | HTTP/2 · TLS | **37,750**<br><sub>(108 MiB / 33.9% CPU · 35.9 µs CPU/req)</sub> | **36,974**<br><sub>(110 MiB / 34.3% CPU · 37.1 µs CPU/req)</sub> | **0.96×** | **0.94×** |
| HTTP/3 · QUIC | HTTP/3 · QUIC | **14,652**<br><sub>(100 MiB / 37.1% CPU · 101.3 µs CPU/req)</sub> | **14,362**<br><sub>(100 MiB / 37.3% CPU · 103.8 µs CPU/req)</sub> | **1.07×** | **1.05×** |

## macOS — reverse-proxy peer comparison

### Reverse

Median of **3 repeats** on `macos-15` (Apple Silicon M1, 3-core / 7 GB). Bare reverse 5×5 @ `bf0c95436` — `compare-product` [49271856704](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271856704). Warmup 2s / measure 8s; tier `core` runs concurrency 16 and 64 (median of 3); tier `exotic` rows (marked ◇) were not re-measured in this sweep and stay @ `edac0f82f` (one repeat at c=64). Prefer TWP÷peer ratios over absolute RPS. **RPS cells** include median memory / CPU at the peak-RPS step as `<br><sub>(MiB / CPU%)</sub>` (Linux PSS; macOS and Windows Working Set). The RPS workflow installs Homebrew nginx (`http_v3_module`), Homebrew HAProxy with `USE_QUIC` (3.2 source fallback), Envoy (Homebrew bottle or pinned darwin-arm64 1.36.7), Homebrew `libmsquic` (+ `DYLD_*`), and YARP. Use the pinned `macos-15` label, not `macos-latest`. Product 5×5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) — see [Why this comparison is fair](#user-content-why-this-comparison-is-fair).

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · plain | HTTP/1 · plain | **31,645**<br><sub>(95 MiB / 23.4% CPU · 22.2 µs CPU/req)</sub> | 🥇 **37,541**<br><sub>(69 MiB / 22.5% CPU · 18.0 µs CPU/req)</sub> | **25,695**<br><sub>(97 MiB / 28.3% CPU · 33.0 µs CPU/req)</sub> | **13,106**<br><sub>(113 MiB / 29.1% CPU · 66.7 µs CPU/req)</sub> | **18,642**<br><sub>(139 MiB / 28.6% CPU · 46.0 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · plain ◇ | HTTP/2 · plain | **8,832**<br><sub>(118 MiB / 26.2% CPU · 89.1 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **12,270**<br><sub>(99 MiB / 12.5% CPU · 30.6 µs CPU/req)</sub> | 🥇 **13,658**<br><sub>(112 MiB / 34.8% CPU · 76.5 µs CPU/req)</sub> | **9,387**<br><sub>(153 MiB / 37.2% CPU · 119.0 µs CPU/req)</sub> |
| HTTP/1 · plain | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · plain ◇ | HTTP/3 · QUIC | **2,917**<br><sub>(140 MiB / 18.2% CPU · 187.6 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | 🥇 **6,010**<br><sub>(115 MiB / 29.5% CPU · 147.1 µs CPU/req)</sub> | **5,613**<br><sub>(156 MiB / 26.4% CPU · 141.4 µs CPU/req)</sub> |
| HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/2 · plain | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/1 · TLS ◇ | HTTP/3 · QUIC | 🥇 **3,985**<br><sub>(135 MiB / 27.6% CPU · 207.6 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **0**<br><sub>(peak 4,681 · 125 MiB / 27.9% CPU)</sub> | **3,658**<br><sub>(169 MiB / 41.8% CPU · 342.9 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · plain | 🥇 **24,832**<br><sub>(143 MiB / 23.4% CPU · 28.3 µs CPU/req)</sub> | **22,443**<br><sub>(72 MiB / 20.5% CPU · 27.4 µs CPU/req)</sub> | **22,264**<br><sub>(100 MiB / 22.2% CPU · 30.0 µs CPU/req)</sub> | **15,247**<br><sub>(113 MiB / 35.5% CPU · 69.8 µs CPU/req)</sub> | **16,561**<br><sub>(142 MiB / 29.6% CPU · 53.5 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · plain ◇ | HTTP/2 · plain | 🥇 **20,623**<br><sub>(130 MiB / 21.5% CPU · 31.3 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **12,354**<br><sub>(100 MiB / 18.1% CPU · 43.9 µs CPU/req)</sub> | **13,607**<br><sub>(110 MiB / 29.3% CPU · 64.5 µs CPU/req)</sub> | **9,653**<br><sub>(149 MiB / 33.7% CPU · 104.6 µs CPU/req)</sub> |
| HTTP/2 · plain | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · plain ◇ | HTTP/3 · QUIC | **3,686**<br><sub>(145 MiB / 23% CPU · 187.3 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | 🥇 **8,970**<br><sub>(115 MiB / 30.8% CPU · 102.9 µs CPU/req)</sub> | **6,213**<br><sub>(153 MiB / 36.4% CPU · 175.9 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/3 · QUIC | *Not measured* | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · plain | **8,967**<br><sub>(113 MiB / 20.1% CPU · 67.4 µs CPU/req)</sub> | 🥇 **12,884**<br><sub>(89 MiB / 15.7% CPU · 36.6 µs CPU/req)</sub> | **11,910**<br><sub>(109 MiB / 17.5% CPU · 44.0 µs CPU/req)</sub> | **7,566**<br><sub>(127 MiB / 38.5% CPU · 152.6 µs CPU/req)</sub> | **6,340**<br><sub>(193 MiB / 33.5% CPU · 158.4 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC ◇ | HTTP/2 · plain | **6,287**<br><sub>(134 MiB / 35.4% CPU · 168.7 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | 🥇 **9,174**<br><sub>(111 MiB / 18.3% CPU · 59.8 µs CPU/req)</sub> | **6,757**<br><sub>(124 MiB / 39.5% CPU · 175.4 µs CPU/req)</sub> | **5,176**<br><sub>(188 MiB / 43.5% CPU · 252.2 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/3 · QUIC | 🥇 **5,623**<br><sub>(152 MiB / 25.5% CPU · 135.9 µs CPU/req)</sub> | *Not possible (no H3 upstream)* | *Not possible (no H3 upstream)* | **3,894**<br><sub>(124 MiB / 35.6% CPU · 274.5 µs CPU/req)</sub> | **4,955**<br><sub>(189 MiB / 29.3% CPU · 177.2 µs CPU/req)</sub> |

## Editions (CLI / Plus / Intercept)

**Note:** `twp-reverse-http1` and other library rows use Core with **probe-tuned** settings (no logging, no Via header, probe-warmed certs). Edition rows use `titanium run -c twp.yaml` **product defaults** — prefer the ÷baseline ratio column over absolute RPS. Inspector GUI is not spawnable in the harness; session-path overhead is `twp-cli-intercept-http1` (route `RequestHeaderSet` transform). Pre-origin Plus middleware (CIDR/WAF deny-list/JWT/rate-limit/cache) runs on H1 terminate-lite without `SessionEventArgs`; a cache hit skips the origin. WAF is split into two rows: `twp-cli-plus-waf-http1` is deny-list only (`waf.mode=off`, denyPaths that miss `/`); `twp-cli-plus-waf-screen-http1` turns screening on (`waf.mode=detect`, no denyPaths) so headers/cookies/small bodies force the session path. `twp-cli-extauth-http1` pays one allow subrequest per request. `twp-cli-plugin-dotnet-noop-http1` is route middleware whose .NET `PassthroughPlugin` only calls `next`. JWT caches successful bearer validations. CORS only adds response headers on the way out, so it stays on terminate-lite. Circuit breaker and idempotent retry have to see the request or the status code, so they stay on the session path and should land near the intercept row. Maintainer gate thresholds live under [Maintainer notes](#user-content-maintainer-notes).

Median of **3** repeats on `ubuntu-26.04`. Linux rows in this paste were re-measured @ `edac0f82f` (Actions [49086105657](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086105657) and [49086184405](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086184405)). 20 rows are tier `core` (median of 3); 21 rows marked ◇ are tier `exotic` (one repeat at c=64). Warmup 2s / measure 8s; sustain = median peak RPS among SLO-pass steps @ **c=64**. **RPS cells** show sustain; `<sub>` holds peak (when higher) plus `(MiB / CPU%)`. The Gate column is that script's floor.

| Arm | Linux | Lin÷ | Gate |
|---|---:|---:|---|
| `twp-cli-reverse-http1` vs library | **70,885**<br><sub>(94 MiB / 39.2% CPU · 22.1 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-reverse-http1-tls` vs library TLS | **29,285**<br><sub>(120 MiB / 37.8% CPU · 51.7 µs CPU/req)</sub> | **1.04×** | ≥ **0.50×** |
| `twp-cli-reverse-http1-route` vs CLI | **54,692**<br><sub>(97 MiB / 39.8% CPU · 29.1 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-plus-base-http1` vs CLI | **66,667**<br><sub>(100 MiB / 39.2% CPU · 23.5 µs CPU/req)</sub> | **0.97×** | ≥ **0.50×** |
| `twp-cli-plus-cache-http1` (cold) vs CLI | **27,255**<br><sub>(114 MiB / 46.9% CPU · 68.8 µs CPU/req)</sub> | **0.75×** | ≥ **0.50×** |
| `twp-cli-intercept-http1` vs CLI | **34,784**<br><sub>(113 MiB / 40.1% CPU · 46.1 µs CPU/req)</sub> | **0.98×** | ≥ **0.50×** |
| `twp-cli-plus-waf-http1` vs CLI | **51,030**<br><sub>(175 MiB / 41.5% CPU · 32.6 µs CPU/req)</sub> | **0.96×** | ≥ **0.50×** |
| `twp-cli-plus-waf-screen-http1` vs CLI ◇ | **44,869**<br><sub>(176 MiB / 40.6% CPU · 36.2 µs CPU/req)</sub> | **1.12×** | ≥ **0.50×** |
| `twp-cli-plus-cidr-http1` vs CLI | **46,016**<br><sub>(176 MiB / 42.2% CPU · 36.7 µs CPU/req)</sub> | **0.92×** | ≥ **0.50×** |
| `twp-cli-plus-jwt-http1` vs CLI | **28,976**<br><sub>(124 MiB / 45.8% CPU · 63.2 µs CPU/req)</sub> | **0.81×** | ≥ **0.50×** |
| `twp-cli-plus-ratelimit-http1` vs CLI | **33,532**<br><sub>(113 MiB / 44.3% CPU · 52.9 µs CPU/req)</sub> | **0.91×** | ≥ **0.50×** |
| `twp-cli-plus-fleet-ratelimit-http1` vs CLI ◇ | **43,596**<br><sub>(182 MiB / 45.1% CPU · 41.4 µs CPU/req)</sub> | **1.20×** | ≥ **0.50×** |
| `twp-cli-plus-manager-agent-http1` vs CLI ◇ | **54,859**<br><sub>(97 MiB / 41.2% CPU · 30.0 µs CPU/req)</sub> | **1.39×** | ≥ **0.50×** |
| `twp-cli-plus-resilience-http1` vs CLI | **68,699**<br><sub>(106 MiB / 40.0% CPU · 23.3 µs CPU/req)</sub> | **0.97×** | ≥ **0.50×** |
| `twp-cli-plus-discovery-file-http1` vs CLI ◇ | **36,083**<br><sub>(99 MiB / 41.2% CPU · 45.7 µs CPU/req)</sub> | **1.50×** | ≥ **0.50×** |
| `twp-cli-plus-metrics-scrape-http1` vs CLI | **47,624**<br><sub>(103 MiB / 40.4% CPU · 33.9 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-plus-cache-hit-http1` vs cache cold | **57,134**<br><sub>(114 MiB / 47.2% CPU · 33.1 µs CPU/req)</sub> | **2.10×** | ≥ **0.50×** |
| `twp-cli-plus-cors-http1` vs CLI ◇ | **29,426**<br><sub>(109 MiB / 46.9% CPU · 63.8 µs CPU/req)</sub> | **1.22×** | ≥ **0.50×** |
| `twp-cli-plus-circuit-http1` vs CLI ◇ | **58,162**<br><sub>(184 MiB / 44.4% CPU · 30.5 µs CPU/req)</sub> | **1.18×** | ≥ **0.50×** |
| `twp-cli-plus-retry-http1` vs CLI ◇ | **47,030**<br><sub>(184 MiB / 45.0% CPU · 38.3 µs CPU/req)</sub> | **1.23×** | ≥ **0.50×** |
| `twp-cli-extauth-http1` vs CLI | **21,806**<br><sub>(126 MiB / 45.9% CPU · 84.2 µs CPU/req)</sub> | **0.52×** | ≥ **0.50×** |
| `twp-cli-static-http1` vs CLI | **90,705**<br><sub>(108 MiB / 44.0% CPU · 19.4 µs CPU/req)</sub> | **1.81×** | ≥ **0.50×** |
| `twp-cli-logging-http1` vs CLI | **35,112**<br><sub>(93 MiB / 38.7% CPU · 44.0 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-lb-leasttime-http1` vs route | **28,962**<br><sub>(134 MiB / 67.8% CPU · 93.7 µs CPU/req)</sub> | **0.81×** | ≥ **0.50×** |
| `twp-cli-dialect-twp-http1` vs CLI ◇ | **50,228**<br><sub>(83 MiB / 36.4% CPU · 29.0 µs CPU/req)</sub> | **1.25×** | ≥ **0.50×** |
| `twp-cli-script-lua-noop-http1` vs route ◇ | **42,676**<br><sub>(121 MiB / 47.5% CPU · 44.5 µs CPU/req)</sub> | **0.77×** | ≥ **0.50×** |
| `twp-cli-script-lua-header-http1` vs route | **21,105**<br><sub>(121 MiB / 57.0% CPU · 108.0 µs CPU/req)</sub> | **0.58×** | ≥ **0.50×** |
| `twp-cli-script-wasm-noop-http1` vs route | **38,281**<br><sub>(129 MiB / 47.9% CPU · 50.0 µs CPU/req)</sub> | **0.79×** | ≥ **0.50×** |
| `twp-cli-script-lua-slow-upstream-http1` vs slow upstream ◇ | **3,085**<br><sub>(197 MiB / 14.0% CPU · 181.1 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-script-1in50-http1` vs route ◇ | **43,939**<br><sub>(179 MiB / 46.0% CPU · 41.8 µs CPU/req)</sub> | **0.80×** | ≥ **0.50×** |
| `twp-cli-plugin-dotnet-noop-http1` vs route | **39,386**<br><sub>(120 MiB / 46.5% CPU · 47.2 µs CPU/req)</sub> | **0.81×** | ≥ **0.50×** |
| `twp-cli-geo-http1` vs route ◇ | **55,354**<br><sub>(91 MiB / 39.6% CPU · 28.6 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-compress-h2-h2` vs route ◇ | **50,177**<br><sub>(91 MiB / 39.3% CPU · 31.3 µs CPU/req)</sub> | **0.99×** | ≥ **0.50×** |
| `twp-cli-compress-h3` vs route ◇ | **36,334**<br><sub>(91 MiB / 40.6% CPU · 44.7 µs CPU/req)</sub> | **1.13×** | ≥ **0.50×** |
| `twp-cli-health-grpc-http1` vs route ◇ | **70,113**<br><sub>(91 MiB / 39.5% CPU · 22.6 µs CPU/req)</sub> | **1.02×** | ≥ **0.50×** |
| `twp-cli-zoneaware-http1` vs route ◇ | **55,721**<br><sub>(90 MiB / 39.1% CPU · 28.1 µs CPU/req)</sub> | **1.01×** | ≥ **0.50×** |
| `twp-cli-tcp-tlsterm` vs route ◇ | **51,083**<br><sub>(92 MiB / 39.9% CPU · 31.2 µs CPU/req)</sub> | **1.07×** | ≥ **0.50×** |
| `twp-ws-h3` vs route ◇ | **53,921**<br><sub>(91 MiB / 40.7% CPU · 30.2 µs CPU/req)</sub> | **0.98×** | ≥ **0.50×** |
| `twp-cli-compress-zstd-http1` vs route ◇ | **50,493**<br><sub>(91 MiB / 40.1% CPU · 31.7 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |
| `twp-cli-overload-http1` vs route ◇ | **35,807**<br><sub>(91 MiB / 41.2% CPU · 46.0 µs CPU/req)</sub> | **1.12×** | ≥ **0.50×** |
| `twp-cli-hotrestart-http1` vs route ◇ | **68,880**<br><sub>(91 MiB / 39.6% CPU · 23.0 µs CPU/req)</sub> | **1.00×** | ≥ **0.50×** |

`validate-edition-gates.ps1` floors are **0.50×**. Each ÷ column uses the two arms from the same job. Circuit breaker and idempotent retry stay on the session path, so a ratio near intercept is expected. Local smoke ratios are pre-CI validation only and are not published.

## Heavier reverse workloads

Same runners and harness as the tiny-GET tables, but with larger bodies, POST, lossy links, TLS cost, and architecture-sensitive paths (slow consumer / early response / duplex). **PUT with the same body is the same proxy work as POST; DELETE with no body matches GET** — only POST is published. Bodies/POST/lossy stay **half-duplex**. Local cool-paired numbers are for pre-CI validation and are not published. How maintainers refresh these tables (modes, shards, paste scripts) is under [Maintainer notes](#user-content-maintainer-notes). **Larger-body check:** 64 / 256 KiB H2 TLS→H2 TLS is where body copy dominates headers — ratios vs YARP are in the tables below (@ `bf0c95436`; rows marked ◇ stay @ `edac0f82f`), unlike the tiny-GET H2↔H2 medals above. Those cells also show goodput (MiB/s) and µs CPU/req, and the medal on those rows follows goodput.

Lossy link = **userspace** delay/drop shim (not kernel `netem`): TCP gets per-buffer delay + occasional whole-connection stalls (honest head-of-line for multiplexed HTTP/2); UDP is **loss% only** (no per-datagram delay) + drops (QUIC / MsQuic-safe). Lossy tables publish HTTP/1, HTTP/2, and HTTP/3.

### Windows — heavier reverse GET (64 KiB / 256 KiB)

Median of **3** repeats on `windows-latest` @ `bf0c95436`. Source: Actions [49271971228](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271971228) (`compare-bodies`). Warmup 2s / measure 8s. **RPS cells** include `(MiB / CPU%)` footprints. Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Body | Client | Origin | TWP | nginx | YARP |
|---|---|---|---:|---:|---:|
| 64 KiB ◇ | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **6,032**<br><sub>(85 MiB / 24.5% CPU · 377 MiB/s · 162.2 µs CPU/req)</sub> | **882**<br><sub>(145 MiB / 24.6% CPU · 55 MiB/s · 1116.8 µs CPU/req)</sub> | **4,269**<br><sub>(140 MiB / 39.0% CPU · 267 MiB/s · 365.5 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/2 · TLS | HTTP/1 · plain | **5,737**<br><sub>(168 MiB / 33.6% CPU · 359 MiB/s · 234.6 µs CPU/req)</sub> | **952**<br><sub>(145 MiB / 24.9% CPU · 59 MiB/s · 1046.4 µs CPU/req)</sub> | 🥇 **6,326**<br><sub>(140 MiB / 52.3% CPU · 395 MiB/s · 330.8 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **3,604**<br><sub>(132 MiB / 37.5% CPU · 225 MiB/s · 415.8 µs CPU/req)</sub> | *Not possible (no QUIC)* | **3,486**<br><sub>(193 MiB / 55.0% CPU · 218 MiB/s · 631.0 µs CPU/req)</sub> |
| 256 KiB | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **3,177**<br><sub>(139 MiB / 39.3% CPU · 794 MiB/s · 495.0 µs CPU/req)</sub> | **160**<br><sub>(144 MiB / 24.5% CPU · 40 MiB/s · 6134.2 µs CPU/req)</sub> | **2,486**<br><sub>(133 MiB / 46.3% CPU · 621 MiB/s · 744.5 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/1 · plain | **2,748**<br><sub>(161 MiB / 45.5% CPU · 687 MiB/s · 663.0 µs CPU/req)</sub> | **207**<br><sub>(145 MiB / 24.7% CPU · 52 MiB/s · 4781.1 µs CPU/req)</sub> | 🥇 **2,869**<br><sub>(136 MiB / 45.7% CPU · 717 MiB/s · 637.2 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **880**<br><sub>(179 MiB / 53.1% CPU · 220 MiB/s · 2413.1 µs CPU/req)</sub> | *Not possible (no QUIC)* | **468**<br><sub>(184 MiB / 53.3% CPU · 117 MiB/s · 4550.8 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/2 · plain | HTTP/1 · plain | **11,467**<br><sub>(150 MiB / 26.6% CPU · 717 MiB/s · 92.9 µs CPU/req)</sub> | **6,407**<br><sub>(130 MiB / 24.5% CPU · 400 MiB/s · 152.8 µs CPU/req)</sub> | 🥇 **13,086**<br><sub>(130 MiB / 51.7% CPU · 818 MiB/s · 158.0 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **3,890**<br><sub>(182 MiB / 32.1% CPU · 243 MiB/s · 330.6 µs CPU/req)</sub> | *Not possible* | **3,066**<br><sub>(143 MiB / 45.1% CPU · 192 MiB/s · 588.4 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **2,956**<br><sub>(177 MiB / 29.9% CPU · 185 MiB/s · 403.9 µs CPU/req)</sub> | *Not possible* | **2,492**<br><sub>(147 MiB / 42.4% CPU · 156 MiB/s · 680.8 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **2,571**<br><sub>(155 MiB / 55.4% CPU · 161 MiB/s · 861.3 µs CPU/req)</sub> | *Not possible* | **1,834**<br><sub>(202 MiB / 56.9% CPU · 115 MiB/s · 1240.6 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **3,112**<br><sub>(174 MiB / 51.9% CPU · 195 MiB/s · 667.1 µs CPU/req)</sub> | *Not possible (no QUIC)* | **1,765**<br><sub>(211 MiB / 57.0% CPU · 110 MiB/s · 1291.8 µs CPU/req)</sub> |
| 256 KiB ◇ | HTTP/2 · plain | HTTP/1 · plain | 🥇 **5,409**<br><sub>(170 MiB / 36.0% CPU · 1,352 MiB/s · 266.2 µs CPU/req)</sub> | **1,594**<br><sub>(131 MiB / 23.1% CPU · 399 MiB/s · 580.1 µs CPU/req)</sub> | **4,727**<br><sub>(131 MiB / 42.4% CPU · 1,182 MiB/s · 359.2 µs CPU/req)</sub> |
| 256 KiB ◇ | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **3,125**<br><sub>(256 MiB / 42.6% CPU · 781 MiB/s · 544.7 µs CPU/req)</sub> | *Not possible* | **2,520**<br><sub>(156 MiB / 50.5% CPU · 630 MiB/s · 801.1 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **1,488**<br><sub>(191 MiB / 44.5% CPU · 372 MiB/s · 1195.3 µs CPU/req)</sub> | *Not possible* | **1,434**<br><sub>(152 MiB / 42.9% CPU · 359 MiB/s · 1195.6 µs CPU/req)</sub> |
| 256 KiB ◇ | HTTP/3 · QUIC | HTTP/2 · TLS | 🥇 **458**<br><sub>(180 MiB / 50.5% CPU · 115 MiB/s · 4412.0 µs CPU/req)</sub> | *Not possible* | **0**<br><sub>(peak 272 · 164 MiB / 51.6% CPU)</sub> |
| 256 KiB ◇ | HTTP/3 · QUIC | HTTP/1 · TLS | 🥇 **457**<br><sub>(260 MiB / 52.7% CPU · 114 MiB/s · 4611.1 µs CPU/req)</sub> | *Not possible (no QUIC)* | **0**<br><sub>(peak 231 · 165 MiB / 51.1% CPU)</sub> |

nginx/Windows collapses on large reverse bodies in this harness; treat as same-OS only. Prefer the ratio columns; absolute RPS swings by VM.

### Linux — heavier reverse GET (64 KiB / 256 KiB)

Median of **3** repeats @ `bf0c95436`. Source: Actions [49271971228](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271971228) (`compare-bodies`). Warmup 2s / measure 8s. Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

| Body | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| 64 KiB ◇ | HTTP/1 · TLS | HTTP/1 · plain | **7,978**<br><sub>(80 MiB / 25.0% CPU · 499 MiB/s · 125.2 µs CPU/req)</sub> | **8,591**<br><sub>(41 MiB / 50.2% CPU · 537 MiB/s · 233.8 µs CPU/req)</sub> | 🥇 **11,620**<br><sub>(52 MiB / 36.6% CPU · 726 MiB/s · 126.2 µs CPU/req)</sub> | **9,571**<br><sub>(91 MiB / 40.2% CPU · 598 MiB/s · 167.9 µs CPU/req)</sub> | **7,350**<br><sub>(117 MiB / 55.8% CPU · 459 MiB/s · 303.5 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/2 · TLS | HTTP/1 · plain | **8,026**<br><sub>(140 MiB / 31.7% CPU · 502 MiB/s · 157.8 µs CPU/req)</sub> | **11,212**<br><sub>(40 MiB / 42.1% CPU · 701 MiB/s · 150.2 µs CPU/req)</sub> | **10,907**<br><sub>(53 MiB / 34.3% CPU · 682 MiB/s · 125.8 µs CPU/req)</sub> | 🥇 **11,792**<br><sub>(92 MiB / 39.8% CPU · 737 MiB/s · 134.9 µs CPU/req)</sub> | **7,767**<br><sub>(117 MiB / 57.4% CPU · 485 MiB/s · 295.5 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/3 · QUIC | HTTP/1 · plain | **2,575**<br><sub>(104 MiB / 33.5% CPU · 161 MiB/s · 519.7 µs CPU/req)</sub> | **2,639**<br><sub>(53 MiB / 37.1% CPU · 165 MiB/s · 562.8 µs CPU/req)</sub> | 🥇 **3,918**<br><sub>(58 MiB / 29.1% CPU · 245 MiB/s · 297.4 µs CPU/req)</sub> | **3,777**<br><sub>(97 MiB / 50.8% CPU · 236 MiB/s · 537.5 µs CPU/req)</sub> | **2,228**<br><sub>(190 MiB / 56.4% CPU · 139 MiB/s · 1011.5 µs CPU/req)</sub> |
| 256 KiB | HTTP/1 · TLS | HTTP/1 · plain | **3,966**<br><sub>(71 MiB / 27.1% CPU · 992 MiB/s · 273.3 µs CPU/req)</sub> | **2,444**<br><sub>(42 MiB / 50.2% CPU · 611 MiB/s · 822.0 µs CPU/req)</sub> | 🥇 **4,066**<br><sub>(51 MiB / 27.0% CPU · 1,016 MiB/s · 265.5 µs CPU/req)</sub> | **3,599**<br><sub>(103 MiB / 33.9% CPU · 900 MiB/s · 377.2 µs CPU/req)</sub> | **3,285**<br><sub>(125 MiB / 41.5% CPU · 821 MiB/s · 505.4 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/1 · plain | **2,958**<br><sub>(136 MiB / 35.6% CPU · 740 MiB/s · 481.7 µs CPU/req)</sub> | **2,229**<br><sub>(41 MiB / 50.2% CPU · 557 MiB/s · 901.8 µs CPU/req)</sub> | **3,088**<br><sub>(52 MiB / 38.5% CPU · 772 MiB/s · 498.4 µs CPU/req)</sub> | 🥇 **3,416**<br><sub>(110 MiB / 36.2% CPU · 854 MiB/s · 424.2 µs CPU/req)</sub> | **2,851**<br><sub>(126 MiB / 42.3% CPU · 713 MiB/s · 593.7 µs CPU/req)</sub> |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **1,870**<br><sub>(164 MiB / 40.4% CPU · 468 MiB/s · 864.8 µs CPU/req)</sub> | **943**<br><sub>(53 MiB / 35.8% CPU · 236 MiB/s · 1519.9 µs CPU/req)</sub> | 🥇 **2,451**<br><sub>(61 MiB / 34.7% CPU · 613 MiB/s · 565.8 µs CPU/req)</sub> | **1,978**<br><sub>(112 MiB / 45.0% CPU · 495 MiB/s · 910.8 µs CPU/req)</sub> | **1,621**<br><sub>(178 MiB / 51.5% CPU · 405 MiB/s · 1270.8 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/2 · plain | HTTP/1 · plain | **9,179**<br><sub>(131 MiB / 29.5% CPU · 574 MiB/s · 128.4 µs CPU/req)</sub> | 🥇 **11,583**<br><sub>(34 MiB / 43.7% CPU · 724 MiB/s · 150.8 µs CPU/req)</sub> | **10,190**<br><sub>(43 MiB / 28.6% CPU · 637 MiB/s · 112.4 µs CPU/req)</sub> | **11,449**<br><sub>(86 MiB / 39.6% CPU · 716 MiB/s · 138.4 µs CPU/req)</sub> | **8,591**<br><sub>(109 MiB / 55.9% CPU · 537 MiB/s · 260.3 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/2 · TLS | HTTP/2 · plain | **4,604**<br><sub>(148 MiB / 29.1% CPU · 288 MiB/s · 252.8 µs CPU/req)</sub> | *Not possible* | **4,716**<br><sub>(56 MiB / 33.3% CPU · 295 MiB/s · 282.7 µs CPU/req)</sub> | 🥇 **6,979**<br><sub>(94 MiB / 41.1% CPU · 436 MiB/s · 235.4 µs CPU/req)</sub> | **4,164**<br><sub>(146 MiB / 57.6% CPU · 260 MiB/s · 553.3 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/2 · TLS | HTTP/2 · TLS | **6,239**<br><sub>(142 MiB / 27.7% CPU · 390 MiB/s · 177.5 µs CPU/req)</sub> | *Not possible* | **8,540**<br><sub>(58 MiB / 32.0% CPU · 534 MiB/s · 149.7 µs CPU/req)</sub> | 🥇 **8,904**<br><sub>(99 MiB / 38.3% CPU · 557 MiB/s · 172.1 µs CPU/req)</sub> | **5,836**<br><sub>(139 MiB / 49.3% CPU · 365 MiB/s · 337.7 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/3 · QUIC | HTTP/2 · TLS | **3,789**<br><sub>(141 MiB / 45.3% CPU · 237 MiB/s · 478.1 µs CPU/req)</sub> | *Not possible* | 🥇 **5,322**<br><sub>(63 MiB / 37.9% CPU · 333 MiB/s · 285.2 µs CPU/req)</sub> | **3,784**<br><sub>(104 MiB / 46.4% CPU · 236 MiB/s · 490.0 µs CPU/req)</sub> | **2,772**<br><sub>(206 MiB / 53.8% CPU · 173 MiB/s · 776.9 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/3 · QUIC | HTTP/1 · TLS | **4,724**<br><sub>(116 MiB / 41.7% CPU · 295 MiB/s · 352.8 µs CPU/req)</sub> | **2,856**<br><sub>(57 MiB / 23.8% CPU · 178 MiB/s · 333.1 µs CPU/req)</sub> | 🥇 **6,748**<br><sub>(59 MiB / 34.2% CPU · 422 MiB/s · 202.7 µs CPU/req)</sub> | **5,310**<br><sub>(98 MiB / 43.5% CPU · 332 MiB/s · 327.8 µs CPU/req)</sub> | **3,268**<br><sub>(219 MiB / 56.0% CPU · 204 MiB/s · 684.8 µs CPU/req)</sub> |
| 256 KiB ◇ | HTTP/2 · plain | HTTP/1 · plain | **3,047**<br><sub>(154 MiB / 34.4% CPU · 762 MiB/s · 451.8 µs CPU/req)</sub> | **1,955**<br><sub>(34 MiB / 48.6% CPU · 489 MiB/s · 994.3 µs CPU/req)</sub> | **3,231**<br><sub>(42 MiB / 31.3% CPU · 808 MiB/s · 387.0 µs CPU/req)</sub> | 🥇 **3,430**<br><sub>(105 MiB / 33.1% CPU · 857 MiB/s · 386.4 µs CPU/req)</sub> | **2,457**<br><sub>(113 MiB / 50.7% CPU · 614 MiB/s · 825.8 µs CPU/req)</sub> |
| 256 KiB ◇ | HTTP/2 · TLS | HTTP/2 · plain | **2,188**<br><sub>(175 MiB / 38.3% CPU · 547 MiB/s · 700.2 µs CPU/req)</sub> | *Not possible* | **2,468**<br><sub>(64 MiB / 31.4% CPU · 617 MiB/s · 508.5 µs CPU/req)</sub> | 🥇 **2,624**<br><sub>(104 MiB / 32.2% CPU · 656 MiB/s · 491.2 µs CPU/req)</sub> | **1,520**<br><sub>(159 MiB / 54.3% CPU · 380 MiB/s · 1427.9 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **1,972**<br><sub>(198 MiB / 36.4% CPU · 493 MiB/s · 737.1 µs CPU/req)</sub> | *Not possible* | **1,955**<br><sub>(62 MiB / 40.2% CPU · 489 MiB/s · 822.1 µs CPU/req)</sub> | **1,961**<br><sub>(104 MiB / 38.0% CPU · 490 MiB/s · 774.5 µs CPU/req)</sub> | **1,605**<br><sub>(146 MiB / 39.1% CPU · 401 MiB/s · 975.2 µs CPU/req)</sub> |
| 256 KiB ◇ | HTTP/3 · QUIC | HTTP/2 · TLS | **696**<br><sub>(183 MiB / 46.5% CPU · 174 MiB/s · 2669.2 µs CPU/req)</sub> | *Not possible* | 🥇 **1,035**<br><sub>(69 MiB / 35.1% CPU · 259 MiB/s · 1357.3 µs CPU/req)</sub> | **846**<br><sub>(111 MiB / 38.2% CPU · 212 MiB/s · 1808.0 µs CPU/req)</sub> | **584**<br><sub>(207 MiB / 50.6% CPU · 146 MiB/s · 3467.8 µs CPU/req)</sub> |
| 256 KiB ◇ | HTTP/3 · QUIC | HTTP/1 · TLS | **1,484**<br><sub>(207 MiB / 42.8% CPU · 371 MiB/s · 1152.5 µs CPU/req)</sub> | **1,007**<br><sub>(58 MiB / 23.5% CPU · 252 MiB/s · 933.2 µs CPU/req)</sub> | 🥇 **2,411**<br><sub>(62 MiB / 32.6% CPU · 603 MiB/s · 541.0 µs CPU/req)</sub> | **2,056**<br><sub>(111 MiB / 41.2% CPU · 514 MiB/s · 801.1 µs CPU/req)</sub> | **1,290**<br><sub>(225 MiB / 55.0% CPU · 323 MiB/s · 1706.3 µs CPU/req)</sub> |

Prefer the ratio columns; absolute RPS swings by VM.

### macOS — heavier reverse GET (64 KiB / 256 KiB)

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `bf0c95436`. Source: Actions [49271971228](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271971228) (`compare-bodies`). Warmup 2s / measure 8s. Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

| Body | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| 64 KiB | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB ◇ | HTTP/3 · QUIC | HTTP/1 · plain | **1,487**<br><sub>(146 MiB / 29.7% CPU · 93 MiB/s · 600.0 µs CPU/req)</sub> | **2,220**<br><sub>(100 MiB / 25.7% CPU · 139 MiB/s · 347.8 µs CPU/req)</sub> | 🥇 **2,226**<br><sub>(121 MiB / 27.5% CPU · 139 MiB/s · 370.8 µs CPU/req)</sub> | **1,906**<br><sub>(132 MiB / 44.3% CPU · 119 MiB/s · 696.8 µs CPU/req)</sub> | **1,348**<br><sub>(238 MiB / 41.4% CPU · 84 MiB/s · 921.5 µs CPU/req)</sub> |
| 256 KiB | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **262**<br><sub>(170 MiB / 21.6% CPU · 66 MiB/s · 2471.8 µs CPU/req)</sub> | 🥇 **545**<br><sub>(98 MiB / 25.8% CPU · 136 MiB/s · 1420.2 µs CPU/req)</sub> | **309**<br><sub>(peak 526 · 109 MiB / 21.4% CPU · 77 MiB/s · 2074.8 µs CPU/req)</sub> | **444**<br><sub>(151 MiB / 48.1% CPU · 111 MiB/s · 3246.5 µs CPU/req)</sub> | **334**<br><sub>(206 MiB / 36.2% CPU · 84 MiB/s · 3255.1 µs CPU/req)</sub> |
| 64 KiB ◇ | HTTP/2 · plain | HTTP/1 · plain | **3,579**<br><sub>(236 MiB / 22.7% CPU · 224 MiB/s · 190.3 µs CPU/req)</sub> | 🥇 **6,792**<br><sub>(74 MiB / 14.6% CPU · 425 MiB/s · 64.3 µs CPU/req)</sub> | **6,030**<br><sub>(106 MiB / 22.2% CPU · 377 MiB/s · 110.3 µs CPU/req)</sub> | **4,880**<br><sub>(136 MiB / 20.2% CPU · 305 MiB/s · 124.2 µs CPU/req)</sub> | **3,752**<br><sub>(170 MiB / 37.8% CPU · 234 MiB/s · 302.1 µs CPU/req)</sub> |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 64 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB ◇ | HTTP/2 · plain | HTTP/1 · plain | **1,879**<br><sub>(246 MiB / 29.0% CPU · 470 MiB/s · 463.6 µs CPU/req)</sub> | **2,094**<br><sub>(74 MiB / 18.0% CPU · 524 MiB/s · 257.9 µs CPU/req)</sub> | **2,409**<br><sub>(103 MiB / 19.8% CPU · 602 MiB/s · 246.6 µs CPU/req)</sub> | 🥇 **3,064**<br><sub>(153 MiB / 23.2% CPU · 766 MiB/s · 226.9 µs CPU/req)</sub> | **2,007**<br><sub>(173 MiB / 38.1% CPU · 502 MiB/s · 569.9 µs CPU/req)</sub> |
| 256 KiB ◇ | HTTP/2 · TLS | HTTP/2 · plain | 🥇 **579**<br><sub>(229 MiB / 22.6% CPU · 145 MiB/s · 1172.9 µs CPU/req)</sub> | *Not possible* | **560**<br><sub>(131 MiB / 16.8% CPU · 140 MiB/s · 897.8 µs CPU/req)</sub> | **578**<br><sub>(131 MiB / 18.1% CPU · 144 MiB/s · 937.2 µs CPU/req)</sub> | **162**<br><sub>(149 MiB / 29.4% CPU · 40 MiB/s · 5465.0 µs CPU/req)</sub> |
| 256 KiB | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

### Windows — POST 64 KiB request + 64 KiB response

Median of **3** repeats on `windows-latest` @ `bf0c95436`. Source: Actions [49271991701](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271991701) (`compare-post`). Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Client | Origin | TWP | nginx | YARP |
|---|---|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | 🥇 **5,966**<br><sub>(126 MiB / 40.8% CPU · 746 MiB/s · 273.5 µs CPU/req)</sub> | **375**<br><sub>(144 MiB / 24.8% CPU · 47 MiB/s · 2650.3 µs CPU/req)</sub> | **3,887**<br><sub>(134 MiB / 58.2% CPU · 486 MiB/s · 598.5 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | **3,464**<br><sub>(198 MiB / 38.5% CPU · 433 MiB/s · 444.1 µs CPU/req)</sub> | **373**<br><sub>(150 MiB / 24.8% CPU · 47 MiB/s · 2653.8 µs CPU/req)</sub> | 🥇 **3,834**<br><sub>(136 MiB / 48.3% CPU · 479 MiB/s · 504.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **1,358**<br><sub>(166 MiB / 45.5% CPU · 170 MiB/s · 1338.7 µs CPU/req)</sub> | *Not possible (no QUIC)* | **1,296**<br><sub>(200 MiB / 55.5% CPU · 162 MiB/s · 1712.6 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/1 · plain | 🥇 **3,338**<br><sub>(162 MiB / 28.0% CPU · 417 MiB/s · 336.0 µs CPU/req)</sub> | **2,035**<br><sub>(135 MiB / 23.9% CPU · 254 MiB/s · 469.4 µs CPU/req)</sub> | **2,344**<br><sub>(110 MiB / 43.9% CPU · 293 MiB/s · 749.5 µs CPU/req)</sub> |
| HTTP/2 · TLS ◇ | HTTP/2 · plain | **4,192**<br><sub>(169 MiB / 25.5% CPU · 524 MiB/s · 243.2 µs CPU/req)</sub> | *Not possible* | 🥇 **4,559**<br><sub>(159 MiB / 52.0% CPU · 570 MiB/s · 455.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **3,139**<br><sub>(171 MiB / 39.9% CPU · 392 MiB/s · 508.4 µs CPU/req)</sub> | *Not possible* | **2,456**<br><sub>(145 MiB / 48.2% CPU · 307 MiB/s · 784.9 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/2 · TLS | **903**<br><sub>(191 MiB / 40.2% CPU · 113 MiB/s · 1783.3 µs CPU/req)</sub> | *Not possible* | 🥇 **959**<br><sub>(211 MiB / 44.3% CPU · 120 MiB/s · 1846.3 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/1 · TLS | **832**<br><sub>(182 MiB / 39.3% CPU · 104 MiB/s · 1890.2 µs CPU/req)</sub> | *Not possible (no QUIC)* | 🥇 **1,036**<br><sub>(206 MiB / 45.4% CPU · 130 MiB/s · 1752.8 µs CPU/req)</sub> |

TWP leads H2→H1 POST (about **1.1–1.3×** YARP) and H3 POST (about **1.0–1.1×** YARP). H2 TLS→H2 TLS POST sustain is about **1.2–1.4×** YARP.

### Linux — POST 64 KiB request + 64 KiB response

Median of **3** repeats @ `bf0c95436`. Source: Actions [49271991701](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271991701) (`compare-post`). Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | **5,326**<br><sub>(99 MiB / 41.4% CPU · 666 MiB/s · 310.8 µs CPU/req)</sub> | **3,712**<br><sub>(42 MiB / 51.2% CPU · 464 MiB/s · 551.3 µs CPU/req)</sub> | 🥇 **5,609**<br><sub>(54 MiB / 42.4% CPU · 701 MiB/s · 302.2 µs CPU/req)</sub> | **5,205**<br><sub>(91 MiB / 44.4% CPU · 651 MiB/s · 341.5 µs CPU/req)</sub> | **3,293**<br><sub>(120 MiB / 55.8% CPU · 412 MiB/s · 677.4 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | 🥇 **6,297**<br><sub>(161 MiB / 41.5% CPU · 787 MiB/s · 263.4 µs CPU/req)</sub> | **5,951**<br><sub>(46 MiB / 42.5% CPU · 744 MiB/s · 285.5 µs CPU/req)</sub> | **6,211**<br><sub>(55 MiB / 42.6% CPU · 776 MiB/s · 274.5 µs CPU/req)</sub> | **4,696**<br><sub>(peak 6,389 · 86 MiB / 37.5% CPU · 587 MiB/s · 319.7 µs CPU/req)</sub> | **5,034**<br><sub>(130 MiB / 50.9% CPU · 629 MiB/s · 404.1 µs CPU/req)</sub> |
| HTTP/3 · QUIC | HTTP/1 · plain | **2,708**<br><sub>(145 MiB / 44.2% CPU · 338 MiB/s · 652.3 µs CPU/req)</sub> | **1,330**<br><sub>(51 MiB / 41.3% CPU · 166 MiB/s · 1243.1 µs CPU/req)</sub> | 🥇 **3,322**<br><sub>(58 MiB / 41.7% CPU · 415 MiB/s · 501.6 µs CPU/req)</sub> | **0**<br><sub>(89 MiB / 0.2% CPU)</sub> | **2,571**<br><sub>(203 MiB / 51.8% CPU · 321 MiB/s · 805.7 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/1 · plain | **5,201**<br><sub>(169 MiB / 29.5% CPU · 650 MiB/s · 227.1 µs CPU/req)</sub> | **6,305**<br><sub>(40 MiB / 43.4% CPU · 788 MiB/s · 275.3 µs CPU/req)</sub> | 🥇 **6,391**<br><sub>(46 MiB / 29.0% CPU · 799 MiB/s · 181.8 µs CPU/req)</sub> | **0**<br><sub>(peak 6,603 · 87 MiB / 37.4% CPU)</sub> | **4,882**<br><sub>(118 MiB / 55.7% CPU · 610 MiB/s · 456.3 µs CPU/req)</sub> |
| HTTP/2 · TLS ◇ | HTTP/2 · plain | **4,516**<br><sub>(155 MiB / 27.0% CPU · 564 MiB/s · 239.2 µs CPU/req)</sub> | *Not possible* | **5,480**<br><sub>(58 MiB / 32.9% CPU · 685 MiB/s · 240.0 µs CPU/req)</sub> | 🥇 **6,773**<br><sub>(96 MiB / 33.7% CPU · 847 MiB/s · 199.2 µs CPU/req)</sub> | **3,559**<br><sub>(150 MiB / 50.7% CPU · 445 MiB/s · 569.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **6,647**<br><sub>(145 MiB / 35.4% CPU · 831 MiB/s · 213.1 µs CPU/req)</sub> | *Not possible* | **5,477**<br><sub>(57 MiB / 45.9% CPU · 685 MiB/s · 335.5 µs CPU/req)</sub> | **6,113**<br><sub>(100 MiB / 42.7% CPU · 764 MiB/s · 279.3 µs CPU/req)</sub> | **4,163**<br><sub>(130 MiB / 42.2% CPU · 520 MiB/s · 405.7 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/2 · TLS | **1,596**<br><sub>(172 MiB / 36.7% CPU · 199 MiB/s · 920.4 µs CPU/req)</sub> | *Not possible* | 🥇 **3,057**<br><sub>(62 MiB / 30.2% CPU · 382 MiB/s · 394.6 µs CPU/req)</sub> | **0**<br><sub>(88 MiB / 0.1% CPU)</sub> | **1,945**<br><sub>(202 MiB / 53.5% CPU · 243 MiB/s · 1100.5 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/1 · TLS | **858**<br><sub>(145 MiB / 37.5% CPU · 107 MiB/s · 1745.6 µs CPU/req)</sub> | **726**<br><sub>(54 MiB / 44.8% CPU · 91 MiB/s · 2467.8 µs CPU/req)</sub> | 🥇 **1,378**<br><sub>(61 MiB / 30.1% CPU · 172 MiB/s · 873.3 µs CPU/req)</sub> | **0**<br><sub>(90 MiB / 0.3% CPU)</sub> | **1,137**<br><sub>(202 MiB / 53.2% CPU · 142 MiB/s · 1872.8 µs CPU/req)</sub> |

Linux nginx H1/H2/H3 POST completed (nginx.org mainline). TWP÷YARP H1 ≈ **1.5×**; H2→H1 ≈ **1.2×**; H3 ≈ **1.1×**. TWP÷nginx H3 ≈ **6×**.

### macOS — POST 64 KiB request + 64 KiB response

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `bf0c95436`. Source: Actions [49271991701](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271991701) (`compare-post`). Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · plain | **215**<br><sub>(158 MiB / 14.5% CPU · 27 MiB/s · 2021.4 µs CPU/req)</sub> | 🥇 **1,111**<br><sub>(99 MiB / 25.4% CPU · 139 MiB/s · 685.0 µs CPU/req)</sub> | **425**<br><sub>(peak 664 · 109 MiB / 24.2% CPU · 53 MiB/s · 1705.7 µs CPU/req)</sub> | **678**<br><sub>(135 MiB / 45.5% CPU · 85 MiB/s · 2012.5 µs CPU/req)</sub> | **677**<br><sub>(258 MiB / 36.1% CPU · 85 MiB/s · 1599.1 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/1 · plain | **2,362**<br><sub>(241 MiB / 23.1% CPU · 295 MiB/s · 293.7 µs CPU/req)</sub> | 🥇 **3,953**<br><sub>(87 MiB / 15.2% CPU · 494 MiB/s · 115.5 µs CPU/req)</sub> | **3,195**<br><sub>(112 MiB / 19.2% CPU · 399 MiB/s · 180.1 µs CPU/req)</sub> | **2,148**<br><sub>(135 MiB / 16.3% CPU · 268 MiB/s · 228.0 µs CPU/req)</sub> | **1,980**<br><sub>(158 MiB / 42.3% CPU · 248 MiB/s · 640.6 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

### Windows — lossy / high-RTT (H2 HOL / H3 loss)

Userspace **5 ms** one-way delay + **1%** TCP connection stall (H1/H2); UDP is **loss% only** (no per-datagram delay; MsQuic-safe) + **1%** datagram drop (H3); **64 KiB** GET. Median of **3** repeats on `windows-latest` @ `bf0c95436` — [49280240301](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280240301) (`compare-lossy`). Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Client | Origin | TWP | nginx | YARP |
|---|---|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | 🥇 **663**<br><sub>(94 MiB / 7.0% CPU · 41 MiB/s · 424.9 µs CPU/req)</sub> | **635**<br><sub>(145 MiB / 19.6% CPU · 40 MiB/s · 1234.2 µs CPU/req)</sub> | **659**<br><sub>(133 MiB / 6.5% CPU · 41 MiB/s · 396.2 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | **216**<br><sub>(118 MiB / 2.8% CPU · 13 MiB/s · 509.5 µs CPU/req)</sub> | 🥇 **243**<br><sub>(146 MiB / 8.3% CPU · 15 MiB/s · 1366.2 µs CPU/req)</sub> | **237**<br><sub>(117 MiB / 3.4% CPU · 15 MiB/s · 572.9 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/1 · plain | 🥇 **874**<br><sub>(132 MiB / 27.4% CPU · 55 MiB/s · 1254.6 µs CPU/req)</sub> | *Not possible (no QUIC)* | **548**<br><sub>(185 MiB / 26.8% CPU · 34 MiB/s · 1954.0 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/1 · plain | **222**<br><sub>(113 MiB / 5.4% CPU · 14 MiB/s · 974.4 µs CPU/req)</sub> | 🥇 **250**<br><sub>(130 MiB / 1.7% CPU · 16 MiB/s · 277.2 µs CPU/req)</sub> | **245**<br><sub>(104 MiB / 8.5% CPU · 15 MiB/s · 1388.8 µs CPU/req)</sub> |
| HTTP/2 · TLS ◇ | HTTP/2 · plain | **217**<br><sub>(117 MiB / 4.4% CPU · 14 MiB/s · 816.6 µs CPU/req)</sub> | *Not possible* | 🥇 **234**<br><sub>(117 MiB / 10.6% CPU · 15 MiB/s · 1813.8 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | **224**<br><sub>(133 MiB / 3.4% CPU · 14 MiB/s · 599.6 µs CPU/req)</sub> | *Not possible* | 🥇 **236**<br><sub>(118 MiB / 3.5% CPU · 15 MiB/s · 600.5 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/2 · TLS | 🥇 **831**<br><sub>(150 MiB / 28.2% CPU · 52 MiB/s · 1357.9 µs CPU/req)</sub> | *Not possible* | **611**<br><sub>(179 MiB / 36.5% CPU · 38 MiB/s · 2391.6 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/1 · TLS | 🥇 **833**<br><sub>(148 MiB / 29.5% CPU · 52 MiB/s · 1415.9 µs CPU/req)</sub> | *Not possible (no QUIC)* | **552**<br><sub>(170 MiB / 33.3% CPU · 34 MiB/s · 2414.6 µs CPU/req)</sub> |

H1, H2, and H3 loss sustain are in the table. Prefer the ratio columns.

### Linux — lossy / high-RTT (H2 HOL / H3 loss)

Median of **3** repeats @ `bf0c95436`. Source: [49280240301](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280240301) (`compare-lossy`; lossy H3 uses `quic-http3`, UDP drop-only). Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | **1,219**<br><sub>(66 MiB / 6.6% CPU · 76 MiB/s · 215.2 µs CPU/req)</sub> | 🥇 **1,220**<br><sub>(42 MiB / 8.2% CPU · 76 MiB/s · 269.4 µs CPU/req)</sub> | **1,218**<br><sub>(51 MiB / 4.2% CPU · 76 MiB/s · 136.7 µs CPU/req)</sub> | **1,215**<br><sub>(88 MiB / 6.4% CPU · 76 MiB/s · 212.1 µs CPU/req)</sub> | **1,215**<br><sub>(104 MiB / 10.4% CPU · 76 MiB/s · 341.7 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/1 · plain | **515**<br><sub>(99 MiB / 6.9% CPU · 32 MiB/s · 533.1 µs CPU/req)</sub> | 🥇 **572**<br><sub>(41 MiB / 7.0% CPU · 36 MiB/s · 493.1 µs CPU/req)</sub> | **548**<br><sub>(51 MiB / 4.3% CPU · 34 MiB/s · 312.4 µs CPU/req)</sub> | **508**<br><sub>(88 MiB / 4.7% CPU · 32 MiB/s · 368.4 µs CPU/req)</sub> | **510**<br><sub>(89 MiB / 8.8% CPU · 32 MiB/s · 688.0 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/1 · plain | **1,368**<br><sub>(118 MiB / 22.6% CPU · 85 MiB/s · 659.8 µs CPU/req)</sub> | 🥇 **1,471**<br><sub>(52 MiB / 20.8% CPU · 92 MiB/s · 565.2 µs CPU/req)</sub> | **1,377**<br><sub>(60 MiB / 15.0% CPU · 86 MiB/s · 434.9 µs CPU/req)</sub> | **1,305**<br><sub>(96 MiB / 20.6% CPU · 82 MiB/s · 631.0 µs CPU/req)</sub> | **1,162**<br><sub>(175 MiB / 34.2% CPU · 73 MiB/s · 1179.5 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/1 · plain | **506**<br><sub>(90 MiB / 6.6% CPU · 32 MiB/s · 518.9 µs CPU/req)</sub> | 🥇 **597**<br><sub>(34 MiB / 3.8% CPU · 37 MiB/s · 251.1 µs CPU/req)</sub> | **539**<br><sub>(41 MiB / 2.0% CPU · 34 MiB/s · 150.0 µs CPU/req)</sub> | **510**<br><sub>(85 MiB / 2.3% CPU · 32 MiB/s · 178.8 µs CPU/req)</sub> | **518**<br><sub>(98 MiB / 9.6% CPU · 32 MiB/s · 743.5 µs CPU/req)</sub> |
| HTTP/2 · TLS ◇ | HTTP/2 · plain | **506**<br><sub>(84 MiB / 9.4% CPU · 32 MiB/s · 742.2 µs CPU/req)</sub> | *Not possible* | 🥇 **555**<br><sub>(55 MiB / 4.8% CPU · 35 MiB/s · 344.3 µs CPU/req)</sub> | **506**<br><sub>(88 MiB / 5.5% CPU · 32 MiB/s · 432.2 µs CPU/req)</sub> | **510**<br><sub>(110 MiB / 19.6% CPU · 32 MiB/s · 1533.2 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · TLS | **513**<br><sub>(95 MiB / 4.9% CPU · 32 MiB/s · 380.4 µs CPU/req)</sub> | *Not possible* | 🥇 **597**<br><sub>(52 MiB / 3.7% CPU · 37 MiB/s · 245.4 µs CPU/req)</sub> | **509**<br><sub>(91 MiB / 3.8% CPU · 32 MiB/s · 294.6 µs CPU/req)</sub> | **514**<br><sub>(97 MiB / 7.7% CPU · 32 MiB/s · 598.6 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/2 · TLS | **1,820**<br><sub>(143 MiB / 26.9% CPU · 114 MiB/s · 591.4 µs CPU/req)</sub> | *Not possible* | **1,894**<br><sub>(64 MiB / 16.1% CPU · 118 MiB/s · 339.1 µs CPU/req)</sub> | 🥇 **1,912**<br><sub>(100 MiB / 24.4% CPU · 119 MiB/s · 510.8 µs CPU/req)</sub> | **1,296**<br><sub>(177 MiB / 40.5% CPU · 81 MiB/s · 1250.8 µs CPU/req)</sub> |
| HTTP/3 · QUIC ◇ | HTTP/1 · TLS | **1,698**<br><sub>(129 MiB / 24.8% CPU · 106 MiB/s · 584.6 µs CPU/req)</sub> | 🥇 **1,942**<br><sub>(57 MiB / 17.7% CPU · 121 MiB/s · 363.9 µs CPU/req)</sub> | **1,892**<br><sub>(62 MiB / 16.5% CPU · 118 MiB/s · 348.9 µs CPU/req)</sub> | **1,828**<br><sub>(97 MiB / 22.8% CPU · 114 MiB/s · 497.7 µs CPU/req)</sub> | **1,310**<br><sub>(167 MiB / 38.7% CPU · 82 MiB/s · 1181.7 µs CPU/req)</sub> |

TWP H2 HOL ≫ YARP (~**7.8×**). H3 TWP÷YARP ≈ **1.07×**.

### macOS — lossy / high-RTT (H2 HOL / H3 loss)

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `edac0f82f`. Source: [49086164270](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086164270) (`compare-lossy`; lossy H3 uses `quic-http3`, UDP drop-only). Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

| Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---:|---:|---:|---:|---:|
| HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC ◇ | HTTP/1 · plain | **352**<br><sub>(140 MiB / 14.9% CPU · 22 MiB/s · 1268.9 µs CPU/req)</sub> | 🥇 **1,487**<br><sub>(97 MiB / 15.8% CPU · 93 MiB/s · 319.6 µs CPU/req)</sub> | **565**<br><sub>(119 MiB / 17.3% CPU · 35 MiB/s · 920.2 µs CPU/req)</sub> | **718**<br><sub>(132 MiB / 26.9% CPU · 45 MiB/s · 1124.0 µs CPU/req)</sub> | **670**<br><sub>(236 MiB / 35.8% CPU · 42 MiB/s · 1601.5 µs CPU/req)</sub> |
| HTTP/2 · plain ◇ | HTTP/1 · plain | 🥇 **208**<br><sub>(143 MiB / 3.7% CPU · 13 MiB/s · 528.4 µs CPU/req)</sub> | **206**<br><sub>(74 MiB / 0.8% CPU · 13 MiB/s · 123.5 µs CPU/req)</sub> | **192**<br><sub>(101 MiB / 1.6% CPU · 12 MiB/s · 247.3 µs CPU/req)</sub> | **192**<br><sub>(128 MiB / 1.8% CPU · 12 MiB/s · 278.4 µs CPU/req)</sub> | **200**<br><sub>(143 MiB / 7.0% CPU · 12 MiB/s · 1053.5 µs CPU/req)</sub> |
| HTTP/2 · TLS | HTTP/2 · plain | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| HTTP/3 · QUIC | HTTP/1 · TLS | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

### Architecture-sensitive

These runs isolate slow app readers, origin-early response, HTTP/2 duplex, and WebSocket echo. Treat them as shape tests: see [Technique 1: concurrency sweep as a shape test](Performance-Profiling#user-content-technique-1-concurrency-sweep-as-a-shape-test).

Median of **3** repeats on matched 4 vCPU / 16 GiB runners @ `bf0c95436` ([49272010863](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49272010863)). Slow consumer = 256 KiB GET, 16 KiB read + 8 ms sleep. Early response = 64 KiB POST, origin writes after 8 KiB. Duplex HTTP/2 = overlapping 64 KiB POST on H2 TLS↔H2 TLS. WebSocket row = H1 Upgrade echo round-trips/sec (not RFC 8441; see WebSocket RFC 8441 table below). Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

Lossy-link runs (slow **network**) are already published above; they are not a slow **app** reader.

#### Windows

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Scenario | Client | Origin | TWP | nginx | YARP |
|---|---|---|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | **248**<br><sub>(107 MiB / 5.1% CPU · 62 MiB/s · 825.5 µs CPU/req)</sub> | **228**<br><sub>(147 MiB / 23.6% CPU · 57 MiB/s · 4129.6 µs CPU/req)</sub> | 🥇 **248**<br><sub>(123 MiB / 5.9% CPU · 62 MiB/s · 959.2 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | **252**<br><sub>(128 MiB / 4.2% CPU · 63 MiB/s · 661.6 µs CPU/req)</sub> | **242**<br><sub>(146 MiB / 21.2% CPU · 60 MiB/s · 3508.3 µs CPU/req)</sub> | 🥇 **256**<br><sub>(123 MiB / 4.7% CPU · 64 MiB/s · 741.8 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **245**<br><sub>(153 MiB / 24.3% CPU · 61 MiB/s · 3967.3 µs CPU/req)</sub> | *Not possible (no QUIC)* | **40**<br><sub>(160 MiB / 48.6% CPU · 10 MiB/s · 48287.8 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **7,798**<br><sub>(128 MiB / 40.2% CPU · 975 MiB/s · 206.4 µs CPU/req)</sub> | **478**<br><sub>(147 MiB / 24.8% CPU · 60 MiB/s · 2072.8 µs CPU/req)</sub> | **5,341**<br><sub>(134 MiB / 55.6% CPU · 668 MiB/s · 416.3 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | 🥇 **7,088**<br><sub>(204 MiB / 39.7% CPU · 886 MiB/s · 224.2 µs CPU/req)</sub> | **651**<br><sub>(150 MiB / 24.9% CPU · 81 MiB/s · 1530.7 µs CPU/req)</sub> | **6,712**<br><sub>(138 MiB / 46.1% CPU · 839 MiB/s · 274.8 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | **742**<br><sub>(175 MiB / 22.7% CPU · 93 MiB/s · 1225.5 µs CPU/req)</sub> | *Not possible (no QUIC)* | 🥇 **1,209**<br><sub>(220 MiB / 52.9% CPU · 151 MiB/s · 1751.6 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) ◇ | HTTP/2 · plain | HTTP/1 · plain | 🥇 **333**<br><sub>(129 MiB / 10.2% CPU · 83 MiB/s · 1220.3 µs CPU/req)</sub> | **248**<br><sub>(131 MiB / 5.7% CPU · 62 MiB/s · 911.3 µs CPU/req)</sub> | **242**<br><sub>(111 MiB / 11.9% CPU · 60 MiB/s · 1970.2 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/2 · TLS | **248**<br><sub>(178 MiB / 8.2% CPU · 62 MiB/s · 1317.7 µs CPU/req)</sub> | *Not possible* | 🥇 **250**<br><sub>(136 MiB / 7.6% CPU · 63 MiB/s · 1215.2 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/2 · TLS | **3,638**<br><sub>(peak 4,045 · 121 MiB / 35.2% CPU · 455 MiB/s · 386.6 µs CPU/req)</sub> | *Not possible* | 🥇 **3,651**<br><sub>(161 MiB / 53.2% CPU · 456 MiB/s · 582.6 µs CPU/req)</sub> |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | 🥇 **4,872**<br><sub>(peak 5,197 · 131 MiB / 35.9% CPU · 609 MiB/s · 294.7 µs CPU/req)</sub> | *Not possible* | **4,799**<br><sub>(172 MiB / 51.9% CPU · 600 MiB/s · 432.2 µs CPU/req)</sub> |
| Duplex (WebSocket / H1 Upgrade) | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **19,210**<br><sub>(93 MiB / 41.6% CPU · 86.6 µs CPU/req)</sub> | **13,884**<br><sub>(146 MiB / 24.3% CPU · 70.1 µs CPU/req)</sub> | **18,370**<br><sub>(94 MiB / 46.4% CPU · 101.1 µs CPU/req)</sub> |

#### Linux

| Scenario | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | **473**<br><sub>(68 MiB / 7.9% CPU · 118 MiB/s · 669.2 µs CPU/req)</sub> | **472**<br><sub>(41 MiB / 15.4% CPU · 118 MiB/s · 1308.2 µs CPU/req)</sub> | 🥇 **473**<br><sub>(50 MiB / 5.8% CPU · 118 MiB/s · 488.5 µs CPU/req)</sub> | **473**<br><sub>(97 MiB / 7.9% CPU · 118 MiB/s · 669.3 µs CPU/req)</sub> | **466**<br><sub>(111 MiB / 13.0% CPU · 116 MiB/s · 1118.7 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | 🥇 **480**<br><sub>(134 MiB / 13.8% CPU · 120 MiB/s · 1151.9 µs CPU/req)</sub> | **480**<br><sub>(41 MiB / 11.2% CPU · 120 MiB/s · 929.6 µs CPU/req)</sub> | **475**<br><sub>(50 MiB / 7.5% CPU · 119 MiB/s · 630.3 µs CPU/req)</sub> | **478**<br><sub>(104 MiB / 8.5% CPU · 120 MiB/s · 708.3 µs CPU/req)</sub> | **473**<br><sub>(109 MiB / 17.0% CPU · 118 MiB/s · 1439.6 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **480**<br><sub>(125 MiB / 17.0% CPU · 120 MiB/s · 1417.0 µs CPU/req)</sub> | **476**<br><sub>(53 MiB / 17.2% CPU · 119 MiB/s · 1446.1 µs CPU/req)</sub> | **474**<br><sub>(56 MiB / 7.9% CPU · 118 MiB/s · 665.3 µs CPU/req)</sub> | **479**<br><sub>(109 MiB / 18.2% CPU · 120 MiB/s · 1517.4 µs CPU/req)</sub> | **468**<br><sub>(154 MiB / 46.1% CPU · 117 MiB/s · 3933.4 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | **4,916**<br><sub>(99 MiB / 44.5% CPU · 614 MiB/s · 362.1 µs CPU/req)</sub> | **3,629**<br><sub>(41 MiB / 52.0% CPU · 454 MiB/s · 573.6 µs CPU/req)</sub> | 🥇 **5,588**<br><sub>(54 MiB / 45.4% CPU · 699 MiB/s · 324.6 µs CPU/req)</sub> | **0**<br><sub>(peak 2,617 · 88 MiB / 24.3% CPU)</sub> | **3,215**<br><sub>(121 MiB / 57.2% CPU · 402 MiB/s · 711.8 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | **5,437**<br><sub>(184 MiB / 42.8% CPU · 680 MiB/s · 314.7 µs CPU/req)</sub> | **5,150**<br><sub>(46 MiB / 43.2% CPU · 644 MiB/s · 335.9 µs CPU/req)</sub> | 🥇 **5,595**<br><sub>(55 MiB / 42.8% CPU · 699 MiB/s · 305.7 µs CPU/req)</sub> | **0**<br><sub>(peak 5,198 · 100 MiB / 46.8% CPU)</sub> | **4,563**<br><sub>(131 MiB / 50.8% CPU · 570 MiB/s · 445.7 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | **2,531**<br><sub>(178 MiB / 37.9% CPU · 316 MiB/s · 599.6 µs CPU/req)</sub> | **1,763**<br><sub>(55 MiB / 40.5% CPU · 220 MiB/s · 917.6 µs CPU/req)</sub> | **2,373**<br><sub>(64 MiB / 34.9% CPU · 297 MiB/s · 588.0 µs CPU/req)</sub> | **0**<br><sub>(89 MiB / 0.1% CPU)</sub> | 🥇 **2,815**<br><sub>(237 MiB / 49.2% CPU · 352 MiB/s · 699.4 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) ◇ | HTTP/2 · plain | HTTP/1 · plain | **480**<br><sub>(106 MiB / 10.1% CPU · 120 MiB/s · 838.5 µs CPU/req)</sub> | **480**<br><sub>(34 MiB / 5.5% CPU · 120 MiB/s · 460.9 µs CPU/req)</sub> | 🥇 **481**<br><sub>(41 MiB / 3.0% CPU · 120 MiB/s · 247.0 µs CPU/req)</sub> | **480**<br><sub>(100 MiB / 4.3% CPU · 120 MiB/s · 361.7 µs CPU/req)</sub> | **480**<br><sub>(105 MiB / 12.9% CPU · 120 MiB/s · 1072.1 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/2 · TLS | **472**<br><sub>(129 MiB / 21.9% CPU · 118 MiB/s · 1855.6 µs CPU/req)</sub> | *Not possible* | **472**<br><sub>(60 MiB / 18.3% CPU · 118 MiB/s · 1553.9 µs CPU/req)</sub> | 🥇 **474**<br><sub>(98 MiB / 17.0% CPU · 118 MiB/s · 1432.7 µs CPU/req)</sub> | **471**<br><sub>(120 MiB / 26.4% CPU · 118 MiB/s · 2240.3 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/2 · TLS | **0**<br><sub>(peak 3,771 · 149 MiB / 38.8% CPU)</sub> | *Not possible* | **2,738**<br><sub>(58 MiB / 29.2% CPU · 342 MiB/s · 426.9 µs CPU/req)</sub> | **0**<br><sub>(peak 2,798 · 102 MiB / 34.4% CPU)</sub> | 🥇 **3,025**<br><sub>(172 MiB / 52.0% CPU · 378 MiB/s · 688.0 µs CPU/req)</sub> |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | **0**<br><sub>(peak 6,478 · 155 MiB / 36.5% CPU)</sub> | *Not possible* | **4,203**<br><sub>(57 MiB / 25.9% CPU · 525 MiB/s · 246.8 µs CPU/req)</sub> | **0**<br><sub>(peak 4,404 · 102 MiB / 29.6% CPU)</sub> | 🥇 **4,978**<br><sub>(175 MiB / 49.9% CPU · 622 MiB/s · 401.2 µs CPU/req)</sub> |
| Duplex (WebSocket / H1 Upgrade) | HTTP/1 · TLS | HTTP/1 · plain | **30,453**<br><sub>(69 MiB / 37.0% CPU · 48.6 µs CPU/req)</sub> | 🥇 **35,492**<br><sub>(42 MiB / 34.9% CPU · 39.4 µs CPU/req)</sub> | **33,558**<br><sub>(48 MiB / 38.5% CPU · 45.9 µs CPU/req)</sub> | **31,483**<br><sub>(85 MiB / 39.7% CPU · 50.4 µs CPU/req)</sub> | **24,976**<br><sub>(79 MiB / 42.9% CPU · 68.7 µs CPU/req)</sub> |

#### macOS

Median of **3** repeats on `macos-15` (Apple Silicon M1, 3-core / 7 GB) @ `bf0c95436`. Source: Actions [49272010863](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49272010863) (`compare-arch`). Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

| Scenario | Client | Origin | TWP | nginx | HAProxy | Envoy | YARP |
|---|---|---|---:|---:|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | **121**<br><sub>(170 MiB / 10.7% CPU · 30 MiB/s · 2653.2 µs CPU/req)</sub> | **127**<br><sub>(98 MiB / 7.5% CPU · 32 MiB/s · 1780.1 µs CPU/req)</sub> | **165**<br><sub>(115 MiB / 16.6% CPU · 41 MiB/s · 3032.8 µs CPU/req)</sub> | **124**<br><sub>(145 MiB / 18.5% CPU · 31 MiB/s · 4477.0 µs CPU/req)</sub> | 🥇 **176**<br><sub>(211 MiB / 28.6% CPU · 44 MiB/s · 4882.3 µs CPU/req)</sub> |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | **263**<br><sub>(188 MiB / 16.5% CPU · 33 MiB/s · 1879.6 µs CPU/req)</sub> | 🥇 **1,181**<br><sub>(105 MiB / 22.6% CPU · 148 MiB/s · 574.0 µs CPU/req)</sub> | **80**<br><sub>(119 MiB / 21.3% CPU · 10 MiB/s · 7972.6 µs CPU/req)</sub> | **546**<br><sub>(135 MiB / 42.0% CPU · 68 MiB/s · 2305.6 µs CPU/req)</sub> | **515**<br><sub>(238 MiB / 38.1% CPU · 64 MiB/s · 2221.3 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) ◇ | HTTP/2 · plain | HTTP/1 · plain | **112**<br><sub>(156 MiB / 5.7% CPU · 28 MiB/s · 1524.2 µs CPU/req)</sub> | **97**<br><sub>(74 MiB / 1.0% CPU · 24 MiB/s · 319.5 µs CPU/req)</sub> | **111**<br><sub>(103 MiB / 1.3% CPU · 28 MiB/s · 350.7 µs CPU/req)</sub> | **91**<br><sub>(146 MiB / 1.2% CPU · 23 MiB/s · 389.9 µs CPU/req)</sub> | 🥇 **112**<br><sub>(144 MiB / 7.4% CPU · 28 MiB/s · 1983.9 µs CPU/req)</sub> |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | *Not measured* | *Not possible* | *Not measured* | *Not measured* | *Not measured* |
| Duplex (WebSocket / H1 Upgrade) | HTTP/1 · TLS | HTTP/1 · plain | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |

Slow consumer is sleep-bound; H1/H2/H3 sit in the same band. Prefer the ratio columns for early-response, duplex, and WebSocket rows.

### TLS termination cost (H1 TLS → cleartext origin)

Isolates keep-alive tiny GET vs **new connection per request** (handshake-dominated) vs keep-alive **256 KiB**. Product comparison uses RPS and end-to-end latency; TWP can also capture `ClientTlsTiming` when `TWP_RPS_CAPTURE_TLS=1` (child process) — nginx/YARP have no equivalent hook.

#### Windows

Median of **3** repeats on `windows-latest` @ `bf0c95436`. Source: Actions [49282565958](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49282565958). Absolute RPS on GHA swings hard; prefer **TWP÷YARP**. Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Workload | TWP | nginx | YARP |
|---|---:|---:|---:|
| Keep-alive · tiny GET | 🥇 **38,841**<br><sub>(89 MiB / 44.2% CPU · 45.5 µs CPU/req)</sub> | **28,828**<br><sub>(145 MiB / 24.7% CPU · 34.3 µs CPU/req)</sub> | **38,463**<br><sub>(110 MiB / 49.2% CPU · 51.2 µs CPU/req)</sub> |
| New-connection · tiny GET | **689**<br><sub>(97 MiB)</sub> | **376**<br><sub>(144 MiB / 0.9% CPU · 98.8 µs CPU/req)</sub> | 🥇 **1,042**<br><sub>(116 MiB / 6.6% CPU · 254.8 µs CPU/req)</sub> |
| Keep-alive · 256 KiB GET ◇ | 🥇 **1,457**<br><sub>(135 MiB / 28.8% CPU · 364 MiB/s · 791.2 µs CPU/req)</sub> | **0**<br><sub>(peak 144 · 146 MiB / 24.4% CPU)</sub> | **1,214**<br><sub>(131 MiB / 43.5% CPU · 304 MiB/s · 1434.0 µs CPU/req)</sub> |

#### Linux

Median of **3** repeats @ `edac0f82f`. Source: Actions [49082739466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49082739466). Rows marked ◇ are tier `exotic`: **one** repeat at c=64 only, not the median of 3 core repeats. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`. They were not re-measured in this sweep and stay @ `edac0f82f`.

| Workload | TWP | nginx | HAProxy | Envoy | YARP |
|---|---:|---:|---:|---:|---:|
| Keep-alive · tiny GET | **68,906**<br><sub>(63 MiB / 37.6% CPU · 21.8 µs CPU/req)</sub> | 🥇 **76,428**<br><sub>(42 MiB / 35.0% CPU · 18.3 µs CPU/req)</sub> | **68,821**<br><sub>(49 MiB / 39.9% CPU · 23.2 µs CPU/req)</sub> | **40,608**<br><sub>(85 MiB / 54.6% CPU · 53.8 µs CPU/req)</sub> | **43,026**<br><sub>(92 MiB / 44.2% CPU · 41.1 µs CPU/req)</sub> |
| New-connection · tiny GET | 🥇 **2,306**<br><sub>(84 MiB)</sub> | **2,243**<br><sub>(42 MiB)</sub> | **2,124**<br><sub>(50 MiB)</sub> | **2,059**<br><sub>(88 MiB)</sub> | **2,119**<br><sub>(116 MiB)</sub> |
| Keep-alive · 256 KiB GET ◇ | **3,075**<br><sub>(71 MiB / 21.9% CPU · 769 MiB/s · 285.0 µs CPU/req)</sub> | **3,809**<br><sub>(41 MiB / 39.2% CPU · 952 MiB/s · 411.3 µs CPU/req)</sub> | 🥇 **4,541**<br><sub>(52 MiB / 21.9% CPU · 1,135 MiB/s · 192.5 µs CPU/req)</sub> | **4,170**<br><sub>(103 MiB / 27.9% CPU · 1,042 MiB/s · 267.3 µs CPU/req)</sub> | **3,131**<br><sub>(120 MiB / 53.0% CPU · 783 MiB/s · 676.4 µs CPU/req)</sub> |

#### macOS

Median of **3** repeats on `macos-15` @ `4a97cb0d`. Source: Actions [44654011228](https://github.com/justcoding121/titanium-web-proxy/actions/runs/44654011228). These cells were not re-measured in the @ `edac0f82f` suite, whose macOS legs skip TCP TLS 1.3 (dotnet/runtime#138774).

| Workload | TWP | nginx | HAProxy | Envoy | YARP |
|---|---:|---:|---:|---:|---:|
| Keep-alive · tiny GET | 🥇 **18,819**<br><sub>(131 MiB / 31.7% CPU · 50.5 µs CPU/req)</sub> | **15,336**<br><sub>(85 MiB / 15.3% CPU · 30.0 µs CPU/req)</sub> | **15,363**<br><sub>(114 MiB / 23.1% CPU · 45.1 µs CPU/req)</sub> | **9,517**<br><sub>(123 MiB / 29.1% CPU · 91.7 µs CPU/req)</sub> | **16,532**<br><sub>(158 MiB / 29.6% CPU · 53.7 µs CPU/req)</sub> |
| New-connection · tiny GET | **110**<br><sub>(103 MiB / 0.1% CPU · 40.9 µs CPU/req)</sub> | **623**<br><sub>(85 MiB)</sub> | **608**<br><sub>(106 MiB)</sub> | 🥇 **643**<br><sub>(132 MiB / 0.1% CPU · 2.8 µs CPU/req)</sub> | **109**<br><sub>(133 MiB)</sub> |
| Keep-alive · 256 KiB GET | **2,131**<br><sub>(190 MiB / 31.0% CPU · 533 MiB/s · 436.7 µs CPU/req)</sub> | **1,384**<br><sub>(85 MiB / 18.0% CPU · 346 MiB/s · 389.3 µs CPU/req)</sub> | 🥇 **2,361**<br><sub>(119 MiB / 26.4% CPU · 590 MiB/s · 335.2 µs CPU/req)</sub> | **1,977**<br><sub>(156 MiB / 25.9% CPU · 494 MiB/s · 393.5 µs CPU/req)</sub> | **1,973**<br><sub>(191 MiB / 33.1% CPU · 493 MiB/s · 504.1 µs CPU/req)</sub> |

Prefer **TWP÷YARP** in the table. Absolute RPS on GHA swings hard. New-connection is Darwin SslStream-bound for TWP and YARP (handshake p99 SLO **500 ms** on macOS only — Win/Linux stay at **200 ms**).

## Unary gRPC (H2 TLS)

Unary Echo **RPC/s** @ c=64 over H2 TLS→H2 TLS for Titanium, YARP, nginx (`grpc_pass`), HAProxy, and Envoy (OS-possible peers only). Not folded into the architecture-sensitive tables. Median of **3** repeats. Windows and Linux @ `bf0c95436` — [49280255269](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280255269). macOS rows stay @ `4a97cb0d` (that leg was skipped: macOS TCP TLS 1.3 is blocked upstream).

| OS | Titanium | YARP | nginx | HAProxy | Envoy |
|---|---:|---:|---:|---:|---:|
| Windows | 🥇 **37,528**<br><sub>(115 MiB / 30.7% CPU · 32.8 µs CPU/req)</sub> | **25,671**<br><sub>(133 MiB / 44.1% CPU · 68.7 µs CPU/req)</sub> | **0**<br><sub>(149 MiB / 24.6% CPU)</sub> | *Not possible* | *Not possible* |
| Linux | 🥇 **32,652**<br><sub>(108 MiB / 27.0% CPU · 33.1 µs CPU/req)</sub> | **20,454**<br><sub>(119 MiB / 38.9% CPU · 76.1 µs CPU/req)</sub> | **0**<br><sub>(51 MiB / 45.5% CPU)</sub> | **15,697**<br><sub>(47 MiB / 43.4% CPU · 110.6 µs CPU/req)</sub> | **16,949**<br><sub>(85 MiB / 56.1% CPU · 132.3 µs CPU/req)</sub> |
| macOS | 🥇 **15,751**<br><sub>(177 MiB / 19.8% CPU · 37.8 µs CPU/req)</sub> | **14,312**<br><sub>(185 MiB / 35.6% CPU · 74.6 µs CPU/req)</sub> | **0**<br><sub>(85 MiB / 3.0% CPU)</sub> | **0**<br><sub>(109 MiB / 19.3% CPU)</sub> | **15,190**<br><sub>(121 MiB / 30.4% CPU · 59.9 µs CPU/req)</sub> |

## Unary gRPC (H2 TLS → h2c)

Unary Echo **RPC/s** @ c=64 over **H2 TLS → h2c** (edge TLS, cleartext H2 origin). Peers: Titanium, YARP, HAProxy, Envoy. Mode: `compare-grpc` (`*-grpc-h2c`). Median of **3** repeats. Windows and Linux @ `bf0c95436` — [49280255269](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280255269). macOS rows stay @ `4a97cb0d` (that leg was skipped: macOS TCP TLS 1.3 is blocked upstream).

*Not possible:* **nginx** column omitted (no H2 upstream).

| OS | Titanium | YARP | HAProxy | Envoy |
|---|---:|---:|---:|---:|
| Windows | 🥇 **35,801**<br><sub>(113 MiB / 27.8% CPU · 31.1 µs CPU/req)</sub> | **27,630**<br><sub>(125 MiB / 48.1% CPU · 69.7 µs CPU/req)</sub> | *Not possible* | *Not possible* |
| Linux | 🥇 **36,257**<br><sub>(92 MiB / 27.8% CPU · 30.7 µs CPU/req)</sub> | **22,706**<br><sub>(109 MiB / 39.5% CPU · 69.6 µs CPU/req)</sub> | **17,627**<br><sub>(47 MiB / 42.1% CPU · 95.5 µs CPU/req)</sub> | **18,072**<br><sub>(85 MiB / 57.5% CPU · 127.2 µs CPU/req)</sub> |
| macOS | 🥇 **18,100**<br><sub>(178 MiB / 29.0% CPU · 48.0 µs CPU/req)</sub> | **17,795**<br><sub>(183 MiB / 31.1% CPU · 52.5 µs CPU/req)</sub> | **12,050**<br><sub>(123 MiB / 23.0% CPU · 57.3 µs CPU/req)</sub> | **14,932**<br><sub>(120 MiB / 28.3% CPU · 56.8 µs CPU/req)</sub> |

## WebSocket (H1 TLS → H1 TLS)

WebSocket echo round-trips/sec over **dual-TLS** H1 (`proxy_ssl` style). Mode: `compare-ws-h1tls` (`*-duplex-ws-h1tls`). Median of **3** repeats. Windows and Linux @ `bf0c95436` — [49280270116](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280270116). macOS rows stay @ `4a97cb0d` (that leg was skipped: macOS TCP TLS 1.3 is blocked upstream).

| OS | Titanium | YARP | nginx | HAProxy | Envoy |
|---|---:|---:|---:|---:|---:|
| Windows | 🥇 **16,684**<br><sub>(104 MiB / 41.9% CPU · 100.4 µs CPU/req)</sub> | **16,249**<br><sub>(97 MiB / 46.8% CPU · 115.1 µs CPU/req)</sub> | **10,128**<br><sub>(145 MiB / 24.6% CPU · 97.2 µs CPU/req)</sub> | *Not possible* | *Not possible* |
| Linux | **47,915**<br><sub>(78 MiB / 37.6% CPU · 31.4 µs CPU/req)</sub> | **39,886**<br><sub>(90 MiB / 38.9% CPU · 39.0 µs CPU/req)</sub> | 🥇 **57,580**<br><sub>(46 MiB / 35.6% CPU · 24.7 µs CPU/req)</sub> | **54,206**<br><sub>(49 MiB / 38.7% CPU · 28.6 µs CPU/req)</sub> | **52,795**<br><sub>(86 MiB / 37.6% CPU · 28.5 µs CPU/req)</sub> |
| macOS | **13,551**<br><sub>(134 MiB / 27.3% CPU · 60.4 µs CPU/req)</sub> | **15,210**<br><sub>(162 MiB / 26.3% CPU · 52.0 µs CPU/req)</sub> | **14,510**<br><sub>(93 MiB / 11.7% CPU · 24.1 µs CPU/req)</sub> | 🥇 **15,939**<br><sub>(110 MiB / 19.1% CPU · 36.0 µs CPU/req)</sub> | **15,396**<br><sub>(123 MiB / 19.5% CPU · 38.1 µs CPU/req)</sub> |

## WebSocket (H2 TLS 8441 → H1)

WebSocket echo over **RFC 8441** extended CONNECT (H2 TLS client → H1 plain origin). Mode: `compare-ws-h2` (`*-duplex-ws-h2`).

The probe client sets `NoDelay` and writes each HTTP/2 frame as one TLS record. Median of **3** repeats. Windows and Linux @ `bf0c95436` — [49280284819](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280284819). macOS rows stay @ `4a97cb0d` (that leg was skipped: macOS TCP TLS 1.3 is blocked upstream).

*Not possible:* **nginx** column omitted (no RFC 8441 extended CONNECT).

| OS | Titanium | YARP | HAProxy | Envoy |
|---|---:|---:|---:|---:|
| Windows | 🥇 **23,156**<br><sub>(136 MiB / 44.8% CPU · 77.3 µs CPU/req)</sub> | **0**<br><sub>(348 MiB / 17.4% CPU)</sub> | *Not possible* | *Not possible* |
| Linux | 🥇 **47,635**<br><sub>(120 MiB / 39.3% CPU · 33.0 µs CPU/req)</sub> | **0**<br><sub>(708 MiB / 41.8% CPU)</sub> | **46,726**<br><sub>(49 MiB / 40.2% CPU · 34.5 µs CPU/req)</sub> | **0**<br><sub>(83 MiB / 0.4% CPU)</sub> |
| macOS | 🥇 **19,269**<br><sub>(220 MiB / 33.8% CPU · 52.6 µs CPU/req)</sub> | **0**<br><sub>(179 MiB / 11.8% CPU)</sub> | **13,037**<br><sub>(107 MiB / 20.7% CPU · 47.7 µs CPU/req)</sub> | **0**<br><sub>(116 MiB / 0.5% CPU)</sub> |

## Real-world workloads

Bulk transfer, server-sent events, large header blocks, opaque tunnels, and a high connection count. Same harness as the tables above, measured @ `88219ad35`. These rows are tier `core` (not marked ◇). Bulk is the c=32 step this mode runs. Scale is one repeat at c=64 and has no macOS leg.

### Bulk transfer

Streamed 4 MiB download or upload. Median of **3** repeats @ `88219ad35` — [49290518776](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290518776) (`compare-bulk`). Concurrency **32**. The Linux H2 TLS→H2 TLS download leg finished red on its sustain gate; that cell is published as measured.

#### Windows

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Workload | TWP | CLI | nginx | YARP |
| --- | ---: | ---: | ---: | ---: |
| Download 4 MiB · H1 TLS→H1c | 🥇 **313**<br><sub>(101 MiB / 46.9% CPU · 1,253 MiB/s · 5983.4 µs CPU/req)</sub> | **276**<br><sub>(182 MiB / 52.2% CPU · 1,103 MiB/s · 7573.4 µs CPU/req)</sub> | *Not measured* | **195**<br><sub>(116 MiB / 61.7% CPU · 780 MiB/s · 12656.4 µs CPU/req)</sub> |
| Upload 4 MiB · H1 TLS→H1c | 🥇 **175**<br><sub>(97 MiB / 31.0% CPU · 698 MiB/s · 7108.8 µs CPU/req)</sub> | **189**<br><sub>(170 MiB / 35.0% CPU · 756 MiB/s · 7409.5 µs CPU/req)</sub> | *Not measured* | **65**<br><sub>(131 MiB / 59.7% CPU · 259 MiB/s · 36876.5 µs CPU/req)</sub> |
| Download 4 MiB · H2 TLS→H1c | **137**<br><sub>(156 MiB / 43.2% CPU · 550 MiB/s · 12588.1 µs CPU/req)</sub> | *Not measured* | *Not measured* | 🥇 **142**<br><sub>(128 MiB / 61.8% CPU · 567 MiB/s · 17448.1 µs CPU/req)</sub> |
| Upload 4 MiB · H2 TLS→H1c | 🥇 **225**<br><sub>(161 MiB / 34.5% CPU · 899 MiB/s · 6145.1 µs CPU/req)</sub> | *Not measured* | *Not measured* | **140**<br><sub>(121 MiB / 54.0% CPU · 560 MiB/s · 15429.0 µs CPU/req)</sub> |
| Download 4 MiB · H2 TLS→H2 TLS | 🥇 **164**<br><sub>(207 MiB / 36.3% CPU · 658 MiB/s · 8836.5 µs CPU/req)</sub> | *Not measured* | *Not possible (no H2 upstream)* | **160**<br><sub>(147 MiB / 44.0% CPU · 638 MiB/s · 11037.0 µs CPU/req)</sub> |
| Download 4 MiB · H3→H1c | **56**<br><sub>(763 MiB / 43.3% CPU · 223 MiB/s · 31017.9 µs CPU/req)</sub> | *Not measured* | *Not possible (no QUIC)* | 🥇 **64**<br><sub>(164 MiB / 42.4% CPU · 254 MiB/s · 26691.8 µs CPU/req)</sub> |

#### Linux

| Workload | TWP | CLI | nginx | HAProxy | Envoy | YARP |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Download 4 MiB · H1 TLS→H1c | 🥇 **261**<br><sub>(57 MiB / 46.9% CPU · 1,043 MiB/s · 7189.9 µs CPU/req)</sub> | **209**<br><sub>(119 MiB / 49.6% CPU · 835 MiB/s · 9506.5 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | **150**<br><sub>(108 MiB / 62.3% CPU · 600 MiB/s · 16619.1 µs CPU/req)</sub> |
| Upload 4 MiB · H1 TLS→H1c | 🥇 **277**<br><sub>(61 MiB / 32.7% CPU · 1,107 MiB/s · 4726.9 µs CPU/req)</sub> | **283**<br><sub>(111 MiB / 39.1% CPU · 1,133 MiB/s · 5522.6 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | **98**<br><sub>(117 MiB / 64.9% CPU · 390 MiB/s · 26617.4 µs CPU/req)</sub> |
| Download 4 MiB · H2 TLS→H1c | 🥇 **260**<br><sub>(119 MiB / 42.8% CPU · 1,039 MiB/s · 6583.5 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | *Not measured* | **223**<br><sub>(106 MiB / 59.4% CPU · 892 MiB/s · 10651.1 µs CPU/req)</sub> |
| Upload 4 MiB · H2 TLS→H1c | 🥇 **124**<br><sub>(99 MiB / 33.8% CPU · 494 MiB/s · 10950.6 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | *Not measured* | **70**<br><sub>(93 MiB / 52.1% CPU · 280 MiB/s · 29711.8 µs CPU/req)</sub> |
| Download 4 MiB · H2 TLS→H2 TLS | **76**<br><sub>(134 MiB / 39.7% CPU · 306 MiB/s · 20752.9 µs CPU/req)</sub> | *Not measured* | *Not possible (no H2 upstream)* | **86**<br><sub>(74 MiB / 38.8% CPU · 343 MiB/s · 18109.7 µs CPU/req)</sub> | 🥇 **86**<br><sub>(94 MiB / 34.5% CPU · 344 MiB/s · 16065.2 µs CPU/req)</sub> | **57**<br><sub>(122 MiB / 49.7% CPU · 228 MiB/s · 34844.1 µs CPU/req)</sub> |
| Download 4 MiB · H3→H1c | 🥇 **159**<br><sub>(611 MiB / 54.8% CPU · 635 MiB/s · 13806.0 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | *Not measured* | **94**<br><sub>(174 MiB / 60.0% CPU · 374 MiB/s · 25658.1 µs CPU/req)</sub> |

#### macOS

| Workload | TWP | CLI | nginx | HAProxy | Envoy | YARP |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Download 4 MiB · H1 TLS→H1c | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Upload 4 MiB · H1 TLS→H1c | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Download 4 MiB · H2 TLS→H1c | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Upload 4 MiB · H2 TLS→H1c | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| Download 4 MiB · H2 TLS→H2 TLS | *Not measured* | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| Download 4 MiB · H3→H1c | 🥇 **23**<br><sub>(567 MiB / 38.6% CPU · 93 MiB/s · 49900.9 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | *Not measured* | **15**<br><sub>(164 MiB / 35.0% CPU · 60 MiB/s · 69457.0 µs CPU/req)</sub> |

### Server-sent events

`text/event-stream`, **8** flushed events of 128 bytes, **8 ms** apart. Median of **3** repeats @ `88219ad35` — [49290537148](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290537148) (`compare-sse`).

#### Windows

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Workload | TWP | nginx | YARP |
| --- | ---: | ---: | ---: |
| H1 TLS→H1c | 🥇 **26,445**<br><sub>(90 MiB / 43.0% CPU · 65.0 µs CPU/req)</sub> | *Not measured* | **22,515**<br><sub>(114 MiB / 52.2% CPU · 92.7 µs CPU/req)</sub> |
| H2 TLS→H1c | 🥇 **29,751**<br><sub>(108 MiB / 43.5% CPU · 58.4 µs CPU/req)</sub> | **9,616**<br><sub>(145 MiB / 24.8% CPU · 103.1 µs CPU/req)</sub> | **25,192**<br><sub>(112 MiB / 53.2% CPU · 84.4 µs CPU/req)</sub> |
| H3→H1c | 🥇 **21,687**<br><sub>(104 MiB / 40.2% CPU · 74.2 µs CPU/req)</sub> | *Not possible (no QUIC)* | **11,270**<br><sub>(156 MiB / 51.3% CPU · 182.1 µs CPU/req)</sub> |

#### Linux

| Workload | TWP | nginx | HAProxy | Envoy | YARP |
| --- | ---: | ---: | ---: | ---: | ---: |
| H1 TLS→H1c | 🥇 **29,959**<br><sub>(65 MiB / 38.9% CPU · 52.0 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | **19,987**<br><sub>(93 MiB / 47.6% CPU · 95.2 µs CPU/req)</sub> |
| H2 TLS→H1c | 🥇 **52,523**<br><sub>(98 MiB / 37.3% CPU · 28.4 µs CPU/req)</sub> | **49,964**<br><sub>(41 MiB / 36.2% CPU · 29.0 µs CPU/req)</sub> | **49,518**<br><sub>(47 MiB / 39.0% CPU · 31.5 µs CPU/req)</sub> | **32,851**<br><sub>(86 MiB / 56.9% CPU · 69.3 µs CPU/req)</sub> | **37,317**<br><sub>(90 MiB / 43.7% CPU · 46.8 µs CPU/req)</sub> |
| H3→H1c | 🥇 **31,460**<br><sub>(88 MiB / 34.9% CPU · 44.3 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | **19,383**<br><sub>(147 MiB / 46.9% CPU · 96.7 µs CPU/req)</sub> |

#### macOS

| Workload | TWP | nginx | HAProxy | Envoy | YARP |
| --- | ---: | ---: | ---: | ---: | ---: |
| H1 TLS→H1c | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| H2 TLS→H1c | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| H3→H1c | 🥇 **10,010**<br><sub>(117 MiB / 19.5% CPU · 58.6 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | **8,034**<br><sub>(193 MiB / 34.6% CPU · 129.1 µs CPU/req)</sub> |

### Large headers

4 KiB request header block and 4 KiB response header block on the headline wires. Median of **3** repeats @ `88219ad35` — [49290552996](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290552996) (`compare-headers`).

#### Windows

*Not possible:* **HAProxy** and **Envoy** columns are omitted (no official Windows port).

| Workload | TWP | nginx | YARP |
| --- | ---: | ---: | ---: |
| H1 TLS→H1c | 🥇 **16,596**<br><sub>(89 MiB / 41.1% CPU · 99.2 µs CPU/req)</sub> | *Not measured* | **13,396**<br><sub>(125 MiB / 50.1% CPU · 149.6 µs CPU/req)</sub> |
| H2 TLS→H1c | 🥇 **24,145**<br><sub>(103 MiB / 40.2% CPU · 66.6 µs CPU/req)</sub> | **5,965**<br><sub>(146 MiB / 24.6% CPU · 165.0 µs CPU/req)</sub> | **19,336**<br><sub>(136 MiB / 50.9% CPU · 105.4 µs CPU/req)</sub> |
| H2 TLS→H2 TLS | 🥇 **28,610**<br><sub>(116 MiB / 34.8% CPU · 48.7 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | **23,679**<br><sub>(141 MiB / 47.7% CPU · 80.5 µs CPU/req)</sub> |
| H3→H1c | 🥇 **22,423**<br><sub>(126 MiB / 36.1% CPU · 64.5 µs CPU/req)</sub> | *Not possible (no QUIC)* | **15,670**<br><sub>(190 MiB / 48.4% CPU · 123.7 µs CPU/req)</sub> |

#### Linux

| Workload | TWP | nginx | HAProxy | Envoy | YARP |
| --- | ---: | ---: | ---: | ---: | ---: |
| H1 TLS→H1c | 🥇 **44,861**<br><sub>(65 MiB / 37.9% CPU · 33.8 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | **31,882**<br><sub>(116 MiB / 44.3% CPU · 55.6 µs CPU/req)</sub> |
| H2 TLS→H1c | 🥇 **39,325**<br><sub>(92 MiB / 35.4% CPU · 36.0 µs CPU/req)</sub> | **33,619**<br><sub>(41 MiB / 39.7% CPU · 47.2 µs CPU/req)</sub> | **36,893**<br><sub>(47 MiB / 40.1% CPU · 43.5 µs CPU/req)</sub> | **24,967**<br><sub>(87 MiB / 55.5% CPU · 88.9 µs CPU/req)</sub> | **28,483**<br><sub>(109 MiB / 43.9% CPU · 61.6 µs CPU/req)</sub> |
| H2 TLS→H2 TLS | 🥇 **31,960**<br><sub>(100 MiB / 30.3% CPU · 37.9 µs CPU/req)</sub> | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | **21,113**<br><sub>(133 MiB / 40.3% CPU · 76.4 µs CPU/req)</sub> |
| H3→H1c | 🥇 **25,090**<br><sub>(102 MiB / 33.9% CPU · 54.0 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | **17,460**<br><sub>(166 MiB / 47.0% CPU · 107.7 µs CPU/req)</sub> |

#### macOS

| Workload | TWP | nginx | HAProxy | Envoy | YARP |
| --- | ---: | ---: | ---: | ---: | ---: |
| H1 TLS→H1c | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| H2 TLS→H1c | *Not measured* | *Not measured* | *Not measured* | *Not measured* | *Not measured* |
| H2 TLS→H2 TLS | *Not measured* | *Not possible (no H2 upstream)* | *Not measured* | *Not measured* | *Not measured* |
| H3→H1c | 🥇 **3,365**<br><sub>(145 MiB / 19.0% CPU · 169.1 µs CPU/req)</sub> | *Not measured* | *Not measured* | *Not measured* | **3,267**<br><sub>(203 MiB / 35.8% CPU · 328.3 µs CPU/req)</sub> |

### Tunnels

Opaque echo round-trips (not an HTTP request) for CONNECT, SOCKS, and MASQUE, plus forward and upstream-chain HTTP. Library beside the shipped CLI. Median of **3** repeats @ `88219ad35` — [49290568969](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290568969) (`compare-tunnels`). CLI÷library is the shipped `titanium run` sustain divided by the library sustain on the same job.

#### Windows

| Workload | Library | CLI | CLI÷library |
|---|---:|---:|---:|
| HTTP CONNECT | **60,484**<br><sub>(78 MiB / 68.2% CPU · 45.1 µs CPU/req)</sub> | **50,518**<br><sub>(131 MiB / 72.4% CPU · 57.3 µs CPU/req)</sub> | **0.84×** |
| SOCKS4 | **35,591**<br><sub>(76 MiB / 69.0% CPU · 77.6 µs CPU/req)</sub> | **28,739**<br><sub>(129 MiB / 70.2% CPU · 97.7 µs CPU/req)</sub> | **0.81×** |
| SOCKS5 | **60,464**<br><sub>(75 MiB / 68.9% CPU · 45.6 µs CPU/req)</sub> | **51,566**<br><sub>(130 MiB / 71.6% CPU · 55.5 µs CPU/req)</sub> | **0.85×** |
| MASQUE CONNECT-UDP | **25,168**<br><sub>(141 MiB / 48.6% CPU · 77.3 µs CPU/req)</sub> | **23,938**<br><sub>(232 MiB / 49.1% CPU · 82.1 µs CPU/req)</sub> | **0.95×** |
| Forward HTTP | **21,360**<br><sub>(80 MiB / 46.1% CPU · 86.3 µs CPU/req)</sub> | **20,472**<br><sub>(144 MiB / 40.6% CPU · 79.4 µs CPU/req)</sub> | **0.96×** |
| Forward HTTPS | **18,496**<br><sub>(72 MiB / 35.8% CPU · 77.4 µs CPU/req)</sub> | **19,050**<br><sub>(129 MiB / 37.4% CPU · 78.4 µs CPU/req)</sub> | **1.03×** |
| Upstream chain HTTP | **16,204**<br><sub>(102 MiB / 56.9% CPU · 140.4 µs CPU/req)</sub> | **14,774**<br><sub>(174 MiB / 61.2% CPU · 165.8 µs CPU/req)</sub> | **0.91×** |

#### Linux

| Workload | Library | CLI | CLI÷library |
|---|---:|---:|---:|
| HTTP CONNECT | **109,391**<br><sub>(59 MiB / 61.8% CPU · 22.6 µs CPU/req)</sub> | **97,222**<br><sub>(98 MiB / 68.9% CPU · 28.4 µs CPU/req)</sub> | **0.89×** |
| SOCKS4 | **48,481**<br><sub>(58 MiB / 61.8% CPU · 51.0 µs CPU/req)</sub> | **43,910**<br><sub>(97 MiB / 69.9% CPU · 63.7 µs CPU/req)</sub> | **0.91×** |
| SOCKS5 | **69,413**<br><sub>(54 MiB / 58.5% CPU · 33.7 µs CPU/req)</sub> | **64,581**<br><sub>(98 MiB / 67.8% CPU · 42.0 µs CPU/req)</sub> | **0.93×** |
| MASQUE CONNECT-UDP | **1,489**<br><sub>(167 MiB / 37.8% CPU · 1015.7 µs CPU/req)</sub> | **2,068**<br><sub>(190 MiB / 39.9% CPU · 772.2 µs CPU/req)</sub> | **1.39×** |
| Forward HTTP | **73,067**<br><sub>(60 MiB / 39.4% CPU · 21.6 µs CPU/req)</sub> | **75,390**<br><sub>(165 MiB / 40.6% CPU · 21.6 µs CPU/req)</sub> | **1.03×** |
| Forward HTTPS | **59,638**<br><sub>(56 MiB / 30.2% CPU · 20.3 µs CPU/req)</sub> | **61,374**<br><sub>(90 MiB / 31.5% CPU · 20.5 µs CPU/req)</sub> | **1.03×** |
| Upstream chain HTTP | **23,170**<br><sub>(77 MiB / 51.5% CPU · 88.9 µs CPU/req)</sub> | **20,778**<br><sub>(133 MiB / 58.0% CPU · 111.6 µs CPU/req)</sub> | **0.90×** |

#### macOS

| Workload | Library | CLI | CLI÷library |
|---|---:|---:|---:|
| HTTP CONNECT | **32,683**<br><sub>(95 MiB / 28.9% CPU · 26.5 µs CPU/req)</sub> | **38,367**<br><sub>(181 MiB / 40.9% CPU · 32.0 µs CPU/req)</sub> | **1.17×** |
| SOCKS4 | **44,762**<br><sub>(93 MiB / 31.1% CPU · 20.8 µs CPU/req)</sub> | **47,666**<br><sub>(181 MiB / 42.8% CPU · 26.9 µs CPU/req)</sub> | **1.06×** |
| SOCKS5 | **37,034**<br><sub>(94 MiB / 29.8% CPU · 24.2 µs CPU/req)</sub> | **41,540**<br><sub>(180 MiB / 41.7% CPU · 30.1 µs CPU/req)</sub> | **1.12×** |
| MASQUE CONNECT-UDP | *Not measured* | *Not measured* | — |
| Forward HTTP | **27,765**<br><sub>(100 MiB / 21.6% CPU · 23.3 µs CPU/req)</sub> | **30,413**<br><sub>(180 MiB / 23.4% CPU · 23.1 µs CPU/req)</sub> | **1.10×** |
| Forward HTTPS | *Not measured* | *Not measured* | — |
| Upstream chain HTTP | **16,609**<br><sub>(113 MiB / 26.0% CPU · 46.9 µs CPU/req)</sub> | **14,834**<br><sub>(208 MiB / 28.8% CPU · 58.2 µs CPU/req)</sub> | **0.89×** |

### Connection scale

One repeat at c=64 @ `88219ad35` — [49290584864](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290584864) (`compare-scale`). No macOS leg. `c2048` holds 2,048 connections with 64 active workers. The abort-storm leg is a descriptor and RSS leak check; a zero sustain there is the gate's finding, not a dropped sample.

#### Windows

| Workload | Library | CLI | CLI÷library |
|---|---:|---:|---:|
| 2,048 connections | **22,457**<br><sub>(297 MiB / 25.9% CPU · 46.0 µs CPU/req)</sub> | **31,211**<br><sub>(380 MiB / 36.0% CPU · 46.1 µs CPU/req)</sub> | **1.39×** |
| Abort storm | **303**<br><sub>(126 MiB / 25.5% CPU · 95 MiB/s · 3368.6 µs CPU/req)</sub> | **421**<br><sub>(196 MiB / 21.1% CPU · 132 MiB/s · 2001.9 µs CPU/req)</sub> | **1.39×** |
| Expect: 100-continue | **271**<br><sub>(116 MiB / 24.4% CPU · 17 MiB/s · 3609.8 µs CPU/req)</sub> | **275**<br><sub>(179 MiB / 20.0% CPU · 17 MiB/s · 2906.3 µs CPU/req)</sub> | **1.02×** |

#### Linux

| Workload | Library | CLI | CLI÷library |
|---|---:|---:|---:|
| 2,048 connections | **36,845**<br><sub>(236 MiB / 30.6% CPU · 33.3 µs CPU/req)</sub> | **52,508**<br><sub>(279 MiB / 41.2% CPU · 31.4 µs CPU/req)</sub> | **1.43×** |
| Abort storm | **836**<br><sub>(176 MiB / 38.3% CPU · 261 MiB/s · 1831.3 µs CPU/req)</sub> | **1,125**<br><sub>(201 MiB / 27.8% CPU · 351 MiB/s · 989.9 µs CPU/req)</sub> | **1.35×** |
| Expect: 100-continue | **613**<br><sub>(116 MiB / 39.4% CPU · 38 MiB/s · 2569.7 µs CPU/req)</sub> | **847**<br><sub>(135 MiB / 39.8% CPU · 53 MiB/s · 1878.1 µs CPU/req)</sub> | **1.38×** |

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

`rps-suite.yml` takes `tier: core | exotic | all` (default `core`). Per mode, `core ∪ exotic` is every comparison group and the two sets are disjoint, so a core run plus an exotic run covers the whole mode. `core` is the headline set the published tables read and it is dispatched with concurrency `16,64` and `repeats=3`; `exotic` is the long tail, dispatched with concurrency `64` and `repeats=1`, and its rows carry **◇** on this page. `compare-saturation` is unsharded and always keeps the full `8,16,32,64` ladder. `--tier` is applied before `--arm-shard`, so shard keys name the same rows either way; `validate-arm-shards.ps1` asserts the partition, the disjointness, and the batching coverage locally.

### Arm shards (comparison groups)

`--arm-shard` takes a comparison-group key (`h1c-h1c`, from `--print-groups`), not an `i/n` index, so a re-run measures the same row after a peer install flake. `i/n` remains for smoke modes. Paste unions `rps-csv-<os>-shard-*` (`paste-compare-product-wiki.ps1 -RunIds …`). Table “Source: Actions” may list several run URLs for one table — **do not mix SHAs**. A single-row leg allows **60** minutes of ramp and **75** minutes overall. Free GitHub accounts run **20** jobs at once, **5** of them macOS. Give a full suite a quiet window: do not push pull requests or start other macOS jobs while it runs. Re-run infrastructure failures only (`gh run rerun --failed`). A failed gate is a finding and is never re-rolled; publish the last attempt, never the best of several. Core rows on this page were re-measured @ `bf0c95436` (median of **3** repeats at c = 16 and 64). Rows marked **◇** were not in this core sweep and stay @ `edac0f82f` (one repeat at c = 64). Real-world bulk, server-sent events, headers, tunnels, and scale were measured @ `88219ad35`. Runs: `compare-product` [49271856704](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271856704), saturation [49282581808](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49282581808), bodies [49271971228](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271971228), POST [49271991701](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49271991701), lossy [49280240301](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280240301), arch [49272010863](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49272010863), TLS cost [49282565958](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49282565958), gRPC [49280255269](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280255269), WebSocket H1 TLS [49280270116](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280270116), WebSocket H2 [49280284819](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49280284819), bulk [49290518776](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290518776), SSE [49290537148](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290537148), headers [49290552996](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290552996), tunnels [49290568969](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290568969), scale [49290584864](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49290584864). Editions stay @ `edac0f82f` ([49086105657](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086105657) and [49086184405](https://github.com/justcoding121/titanium-web-proxy/actions/runs/49086184405)). `compare-tls-cost` and `compare-bulk` finished red on real gates and are published as measured, not re-rolled. macOS TCP TLS 1.3 cells that are still *Not measured* are the upstream gap (dotnet/runtime#138774). gRPC, WebSocket, and TLS-cost macOS cells that were not in this sweep stay on the prior run called out in those section intros. TWP MITM arms run on Linux only. `compare-editions` runs on Linux only. The historical v2 MITM note below the product tables stays @ `41f4adee` because those run ids are from that fix, not this re-measure.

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
# core + exotic tiers of every mode; the marker script appends the ◇ to exotic-only rows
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
