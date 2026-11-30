> **For contributors** — local laptop cool A/B tables. Not publishable; do not compare these absolutes to [Performance](Performance).

Local Windows laptop debugging / cool A/B tables. **Not publishable** — do not compare these absolutes to [Performance](Performance) GHA tables. Use cool paired ratios as a gate, then re-measure on matched Windows+Linux GHA and paste CI medians onto Performance.

Playbook (harness, dumps, stage timing, Memory techniques) stays on [Performance Profiling](Performance-Profiling).

## Contents

- [Local Windows lab (developer laptop)](#user-content-local-windows-lab-developer-laptop)
- [Local saturation control (laptop)](#user-content-local-saturation-control-laptop)
- [Editions (CLI / Plus stress)](#user-content-editions-cli--plus-stress)
- [Managed TLS on this PC](#user-content-managed-tls-on-this-pc)
- [Managed TLS on linuxmini](#user-content-managed-tls-on-linuxmini)
- [Managed TLS on macmini](#user-content-managed-tls-on-macmini)
- [Managed QUIC on linuxmini](#user-content-managed-quic-on-linuxmini)
- [Managed QUIC on this PC and on macmini](#user-content-managed-quic-on-this-pc-and-on-macmini)

## Local Windows lab (developer laptop)

Local debug setup and historical High-perf / cool-paired tables. **Do not paste these absolutes onto [Performance](Performance)** — that page is CI-only. Use this section to iterate: cool A/B, then publish from GHA.

### Measurement environment


|         |                                                                 |
| ------- | --------------------------------------------------------------- |
| OS      | Windows 11 (10.0.26200)                                         |
| CPU     | 11th Gen Intel Core i7-1185G7 @ 3.00 GHz (8 logical processors) |
| RAM     | 31.8 GiB                                                        |
| Runtime | .NET 10.0.10                                                    |
| nginx   | nginx/Windows **1.31.3**                                        |
| YARP    | Yarp.ReverseProxy **2.3.0**                                     |
| Harness | RpsLoadProbe Release; arms run **sequentially**                 |


This box is **8 logical / ~32 GiB** — not the 4 vCPU / 16 GiB GHA class. Treat ratios as the local gate; re-measure on CI before claiming a publishable win.

**Cool** = ~2 min idle, then paired A/B (alternate who goes first; **mean of both orders @ c=32**) — **authoritative local gate**; reverse tiny-GET / body cells below use those cool absolutes when cited. **Heated** = long sequential matrix (thermal skew). **🥇** = higher cool sustain in that row (or heated sustain only when no cool pair exists — noted).

### Windows — Titanium vs nginx vs YARP (laptop)

Client / origin: HTTP version and whether TLS is used (`plain` = cleartext, `TLS` = encrypted, `QUIC` = HTTP/3).

Reverse TWP/YARP cells for cool-audited arms are **cool paired means** (see notes). nginx cells remain the older heated High-perf baseline (nginx was not in the cool pairs). MITM rows below are historical heated 1-rep laptop numbers (`windows-20260822-mitm-full/`); publishable **true MITM** (handlers on) is the separate TWP-only table on [Performance](Performance) from `compare-product` (no nginx/YARP MITM columns). Laptop MITM peer columns here are placeholders (*Not possible*).


| Mode    | Client         | Origin         | TWP sustain    | TWP peak    | TWP Memory | TWP CPU % | nginx sustain            | nginx peak     | YARP sustain             | YARP peak      |
| ------- | -------------- | -------------- | -------------- | ----------- | ---------- | --------- | ------------------------ | -------------- | ------------------------ | -------------- |
| Reverse | HTTP/1 · plain | HTTP/1 · plain | 🥇 **41,390**  | **41,390**  | **81 MiB** | **40.3** | **15,196**               | **18,806**     | **38,772**               | **38,772**     |
| Reverse | HTTP/1 · plain | HTTP/1 · TLS   | 🥇 **30,844**  | **30,844**  | **104 MiB** | **44.2** | *Not possible*           | *Not possible* | **30,621**               | **30,621**     |
| Reverse | HTTP/1 · TLS   | HTTP/1 · plain | 🥇 **35,205**  | **35,205**  | **91 MiB** | **42.1** | **10,252**               | **13,741**     | **29,750**               | **29,750**     |
| Reverse | HTTP/1 · TLS   | HTTP/2 · TLS   | 🥇 **25,540**  | **25,540**  | **141 MiB** | **43.9** | *Not possible*           | *Not possible* | **24,920**               | **24,920**     |
| Reverse | HTTP/1 · TLS   | HTTP/3 · QUIC  | 🥇 **21,819**  | **21,819**  | **121 MiB** | **37.1** | *Not possible* (no QUIC) | *Not possible* | **20,712**               | **20,712**     |
| Reverse | HTTP/2 · plain | HTTP/1 · plain | 🥇 **46,517**  | **46,517**  | **190 MiB** | **46** | *Not possible*           | *Not possible* | **42,994**               | **42,994**     |
| Reverse | HTTP/2 · plain | HTTP/2 · plain | 🥇 **100,568** | **100,568** | **81 MiB** | **36.8** | *Not possible*           | *Not possible* | **86,021**               | **86,021**     |
| Reverse | HTTP/2 · plain | HTTP/2 · TLS   | 🥇 **88,006**  | **88,006**  | **89 MiB** | **33.8** | *Not possible*           | *Not possible* | **84,634**               | **84,634**     |
| Reverse | HTTP/2 · plain | HTTP/3 · QUIC  | 🥇 **27,493**  | **27,493**  | **189 MiB** | **42.5** | *Not possible* (no QUIC) | *Not possible* | **24,535**               | **24,535**     |
| Reverse | HTTP/2 · TLS   | HTTP/1 · plain | 🥇 **49,548**  | **49,548**  | **207 MiB** | **40.6** | **15,793**               | **15,793**     | **49,072**               | **49,072**     |
| Reverse | HTTP/2 · TLS   | HTTP/2 · plain | 🥇 **94,238**  | **94,238**  | **98 MiB** | **33.1** | *Not possible*           | *Not possible* | **81,266**               | **81,266**     |
| Reverse | HTTP/2 · TLS   | HTTP/3 · QUIC  | 🥇 **30,813**  | **30,813**  | **192 MiB** | **43.9** | *Not possible* (no QUIC) | *Not possible* | **24,039**               | **24,039**     |
| Reverse | HTTP/3 · QUIC  | HTTP/1 · plain | **22,325**     | **22,325**  | **236 MiB** | **37** | *Not possible* (no QUIC) | *Not possible* | 🥇 **23,773**            | **23,773**     |
| Reverse | HTTP/3 · QUIC  | HTTP/2 · TLS   | 🥇 **22,297**  | **22,297**  | **224 MiB** | **33.8** | *Not possible* (no QUIC) | *Not possible* | **21,914**               | **21,914**     |
| Reverse | HTTP/3 · QUIC  | HTTP/3 · QUIC  | 🥇 **26,299**  | **26,299**  | **263 MiB** | **38.2** | *Not possible* (no QUIC) | *Not possible* | **14,942**               | **14,942**     |
| MITM    | HTTP/1 · plain | HTTP/1 · plain | **33,484**     | **33,484**  | **77 MiB** | **44.9** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/1 · plain | HTTP/1 · TLS   | **38,193**     | **38,193**  | **101 MiB** | **43.1** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/1 · TLS   | HTTP/1 · plain | **36,037**     | **36,037**  | **89 MiB** | **43.1** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/1 · TLS   | HTTP/2 · TLS   | **42,652**     | **42,652**  | **133 MiB** | **44.8** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/1 · TLS   | HTTP/3 · QUIC  | **28,114**     | **28,114**  | **121 MiB** | **42** | *Not possible* (no QUIC) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/2 · plain | HTTP/1 · plain | **45,905**     | **45,905**  | **209 MiB** | **46.2** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/2 · plain | HTTP/2 · plain | **98,069**     | **98,069**  | **78 MiB** | **33.4** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/2 · plain | HTTP/2 · TLS   | **89,055**     | **89,055**  | **99 MiB** | **33.6** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/2 · plain | HTTP/3 · QUIC  | **41,662**     | **41,662**  | **202 MiB** | **37.4** | *Not possible* (no QUIC) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/2 · TLS   | HTTP/1 · plain | **51,042**     | **51,042**  | **150 MiB** | **44** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/2 · TLS   | HTTP/2 · plain | **97,015**     | **97,015**  | **96 MiB** | **30.4** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/2 · TLS   | HTTP/3 · QUIC  | **40,358**     | **40,358**  | **206 MiB** | **38.7** | *Not possible* (no QUIC) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/3 · QUIC  | HTTP/1 · plain | **22,792**     | **22,792**  | **242 MiB** | **40.3** | *Not possible* (no QUIC) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/3 · QUIC  | HTTP/2 · TLS   | **34,225**     | **34,225**  | **237 MiB** | **39.9** | *Not possible* (no QUIC) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/3 · QUIC  | HTTP/3 · QUIC  | **21,164**     | **21,164**  | **256 MiB** | **38.3** | *Not possible* (no QUIC) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/1 · plain (CONNECT) | HTTP/1 · TLS | **27,238** | **27,238** | **123 MiB** | **42.9** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/1 · TLS   | HTTP/1 · TLS   | **29,186**     | **29,186**  | **98 MiB** | **41.2** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/2 · TLS   | HTTP/2 · TLS   | **79,070**     | **79,070**  | **95 MiB** | **33.5** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/2 · TLS   | HTTP/1 · TLS   | **38,943**     | **38,943**  | **175 MiB** | **43.9** | *Not possible* (no MITM) | *Not possible* | *Not possible* (no MITM) | *Not possible* |
| MITM    | HTTP/3 · QUIC  | HTTP/1 · TLS   | **19,571**     | **19,571**  | **241 MiB** | **38.7** | *Not possible* (no QUIC) | *Not possible* | *Not possible* (no MITM) | *Not possible* |



**TWP Memory / CPU** (heated 1-rep @ tip, `laptop-matrix-memory-20260824/`; warmup 2s / measure 8s; c=8–64): filled from compare-same / compare-bridges / compare-mitm peak-RPS step. Cool RPS cells unchanged. H2→H1 ~190–207 MiB (was ~425 laptop / ~848 CI); no outsized Memory arms vs prior H2 bag leak.
Windows reverse tiny-GET: base matrix **2026-08-20** High-perf, Linux-matched harness (warmup 2s / measure 8s; concurrency 8, 16, 32, 64; median of 3 repeats except H2 TLS→H3 and H3→H1/H2, which have 2). CSVs under `tools/RpsLoadProbe/results/windows-20260820/` (`compare-same`, `compare-bridges`). MITM and heavier reverse: 1-repeat follow-up under `windows-20260820-quick/`. Absolute RPS swings with sequential-arm heat; prefer TWP÷YARP ratios.

**2026-08-21 re-measure (through exact-body + H3 QPACK-normalized names):** H1 plain, H1 TLS, H1→H2, H3→H1, H3→H2 refreshed as mean of both arm orders at c=32 (`win-final-`*). Exact-size H2 origin body materialize (no MemoryStream+ToArray) and `HeaderNamesAreHttp2Normalized` on the H3 fast Request. Other reverse Windows rows still **2026-08-20** unless noted.

**2026-08-22 matrix fill (missing plain cells):** Library fix so cleartext-listen reverse (`DecryptSsl=false`) honors `ForwardCleartext=false` as origin HTTPS (H1 plain→HTTPS). New probe arms: `reverse-http1-to-https` / `yarp-reverse-http1-to-https`, `http-mitm` (explicit plain→plain). Full Windows `compare-same` + `compare-bridges` + plain twins under `tools/RpsLoadProbe/results/windows-20260822-matrix/` (1-rep; warmup 2s / measure 8s; c=8,16,32,64).

**2026-08-22 MITM laptop matrix (historical):** heated 1-rep CSV `tools/RpsLoadProbe/results/windows-20260822-mitm-full/`. Publishable CI **true MITM** (separate TWP-only table + **MITM÷Reverse**): [Performance](Performance) `compare-product` @ `9d7c2966` ([32866706475](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32866706475)).

**Load generators:** Reverse inbound H3 arms use `**dotnet-httpclient`** (`http_version=3.0`, `RequestVersionExact`) after dual-listen reverse H3. MITM H3→H2 / H3→H3 / H3→H1 plain reuse the same dual-listen transparent reverse path as their reverse twins (`ForwardCleartext` / decrypt knobs). Older UDP-only `quic-http3` MITM H3→H1 TLS numbers are dual-crypto extras (`mitm-http3-to-http1`).

**Matched HttpClient TWP÷YARP — table cells are cool absolutes where cited:** **parity audit** `win-parity-audit-20260822-004214/` (both orders @ c=32): H1 plain **41,390 / 38,772** ≈ **1.07×**; H1 TLS **35,205 / 29,750** ≈ **1.18×**; H1→H3 **21,819 / 20,712** ≈ **1.05×**; H3→H3 **26,299 / 14,942** ≈ **1.76×** (YARP soft — treat absolute cautiously). **2026-08-22 cool paste** `win-cool-paste-20260822-063226/` (both orders @ c=32): H1→H2 **25,540 / 24,920** ≈ **1.02×**; H1 plain→HTTPS **30,844 / 30,621** ≈ **1.01×**; h2c→H3 **27,493 / 24,535** ≈ **1.12×**; H2 TLS→H3 **30,813 / 24,039** ≈ **1.28×**; h2c→H1 **46,517 / 42,994** ≈ **1.08×**; H3→H1 **22,325 / 23,773** ≈ **0.94×**; H3→H2 **22,297 / 21,914** ≈ **1.02×**. **2026-08-23 soft coolish (both orders @ c=32, after session-lite H2/H3 gate):** H3→H1 ≈ **1.09×**; h2c→H1 ≈ **1.05×**; H1→H3 ≈ **1.25×**. Published CI Win bridges @ `11e32f1c` still show those three ≤1.00× — tip re-measure @ `62e5efcd` in flight. TWP-led H2 same-protocol rows unchanged (h2c↔h2c ≈ **1.17×**, etc.).

**Attempted H1→H3 micro-opts (2026-08-22, reverted):** Lowercasing H1 request names before QPACK + buffering tiny H3 origin bodies **without draining to FIN** **regressed** cool H1→H3 from ~1.13× to ~0.65× — kept out. **2026-08-23 kept:** same ≤64 KiB eager materialize in `ForwardOverQuicAsync` **plus drain-to-FIN before Dispose** (else RST poisons the QUIC pool → handshake-per-request; first attempt ~1.16×→~0.7×). Cool both orders ≈ **1.03–1.23×** (`cool-h3-origin-eager64-drain-20260823/`). Smoke H2→H3 / H3→H3 still lead; H3→H1 unchanged (~0.98× TY).

**2026-08-22 H3 bridge hot-path (kept):** Decode H2 origin HEADERS into the Response `HeaderCollection` (no second collection + copy). H3→H1 fast path: drain chunked/connection-close origin bodies before pool Release (Kestrel `WriteAsync` often chunked — empty DATA was a correctness bug); lowercase H1 response names once for QPACK; skip `GetOriginHostPort` on warm pool hit. Cool CSVs: `tools/RpsLoadProbe/results/win-h3h1-postfix-20260821-231146/`, `win-h3h1-yarpfirst-20260821-231420/`.

**MITM÷Reverse (laptop historical):** Prefer same-session ratios. Heated `mitm-full` absolutes above are **not** true interception (pre-`EnableHttpInterception` twin). For publishable interception tax use CI **MITM÷Reverse** on [Performance](Performance).

**Why H3 absolute RPS ≪ H2 on this box:** tiny-GET loopback is not where H3 wins. Cool paired H3→H3 now leads YARP (~1.76× on the soft 2026-08-22 audit; High-perf matrix still shows ~0.95×). MsQuic + dual QUIC hops dominate absolute RPS vs H2 same-protocol (~90–100k), not TWP architecture.

nginx/Windows is a limited port — use it for **same-OS** comparison only, not as the industry nginx baseline.

**H2 TLS → H1 plain on Windows:** fair terminate — **TWP leads sustain (~1.01× YARP)** in the current table. Absolute RPS swings with background load; treat as same-OS only.

### Heavier reverse GET (64 KiB / 256 KiB)

1-repeat; warmup 2s / measure 8s; concurrency 8–64. Source: `windows-20260820-quick/compare-bodies`.


| Body    | Client        | Origin         | TWP sustain  | TWP peak   | nginx sustain            | nginx peak     | YARP sustain  | YARP peak  |
| ------- | ------------- | -------------- | ------------ | ---------- | ------------------------ | -------------- | ------------- | ---------- |
| 64 KiB  | HTTP/1 · TLS  | HTTP/1 · plain | **11,414**   | **12,184** | **1,119**                | **1,184**      | 🥇 **12,664** | **13,403** |
| 64 KiB  | HTTP/2 · TLS  | HTTP/1 · plain | 🥇 **7,744** | **7,744**  | **1,030**                | **1,063**      | **6,844**     | **6,844**  |
| 64 KiB  | HTTP/3 · QUIC | HTTP/1 · plain | **1,109**    | **1,109**  | *Not possible* (no QUIC) | *Not possible* | 🥇 **3,108**  | **3,108**  |
| 256 KiB | HTTP/1 · TLS  | HTTP/1 · plain | **3,260**    | **3,260**  | **292**                  | **301**        | 🥇 **3,882**  | **3,934**  |
| 256 KiB | HTTP/2 · TLS  | HTTP/1 · plain | **1,935**    | **1,935**  | **236**                  | **239**        | 🥇 **2,179**  | **2,179**  |
| 256 KiB | HTTP/3 · QUIC | HTTP/1 · plain | **771**      | **771**    | *Not possible* (no QUIC) | *Not possible* | 🥇 **939**    | **939**    |


nginx/Windows collapses on large reverse bodies in this harness; treat as same-OS only.

**2026-08-22 cool re-measure (bodies) — H2→H1 cells are cool means** (`win-bodies-coalesce288-20260822/`, both orders @ c=32): 64 KiB **7,744 / 6,844** ≈ **1.13×** → TWP leads; 256 KiB **1,935 / 2,179** ≈ **0.89×** → YARP leads. H1 TLS→H1 64 KiB still heated (marker follows heated). H3→H1 64 KiB cool ≈ **0.96×** → YARP leads. 256 KiB H1/H3: heated → YARP leads.

### POST 64 KiB request + 64 KiB response

1-repeat; warmup 2s / measure 8s. Source: `windows-20260820-quick/compare-post`.


| Client        | Origin         | TWP sustain  | TWP peak  | nginx sustain  | nginx peak     | YARP sustain | YARP peak |
| ------------- | -------------- | ------------ | --------- | -------------- | -------------- | ------------ | --------- |
| HTTP/1 · TLS  | HTTP/1 · plain | 🥇 **6,003** | **6,160** | **383**        | **413**        | **5,264**    | **5,420** |
| HTTP/2 · TLS  | HTTP/1 · plain | **3,519**    | **3,519** | **357**        | **389**        | 🥇 **4,741** | **4,871** |
| HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **1,973** | **2,001** | *Not possible* | *Not possible* | **1,802**    | **1,893** |


H1 POST: TWP leads (heated and cool). H2 POST: YARP leads — heated ≈ **0.74×**, cool ≈ **~0.88–0.95×** with c=1 TWP ahead (~**1.2×**); residual is multiplex scaling, not single-stream cost. **H3 POST (2026-08-22):** `UpdateContentLength` on streamed uploads stamped CL=0 (`ab16a871`). Heated re-measure `sustain0-verify/h3-post/` (c=8–64): TWP sustain **1,973** / YARP **1,802** ≈ **1.09×**.

### Lossy / high-RTT (H2 HOL / H3 packet loss)

Userspace **5 ms** one-way delay + **1%** stall (TCP) or datagram drop (UDP/QUIC); **64 KiB** GET. 1-repeat; warmup 2s / measure 8s; c=8–64. Source: `windows-20260822-lossy-h3-quic/` (lossy H3 forced to `quic-http3`).


| Client        | Origin         | TWP sustain   | TWP peak   | nginx sustain | nginx peak | YARP sustain | YARP peak |
| ------------- | -------------- | ------------- | ---------- | ------------- | ---------- | ------------ | --------- |
| HTTP/1 · TLS  | HTTP/1 · plain | **578**       | **578**    | **500**       | **500**    | 🥇 **656**   | **656**   |
| HTTP/2 · TLS  | HTTP/1 · plain | **14**        | **15**     | **14**        | **14**     | 🥇 **15**    | **15**    |
| HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **1,572**  | **1,572**  | *Not possible* (no QUIC) | *Not possible* | **0** | **50** |


H1 stays usable; H2 collapses under connection stalls (HOL). **H3 is the protocol-shape win**: TWP H3 sustain ≈ **112×** H2 on the same lossy session (datagram drop, not HOL). YARP H3 did not hold the p99 SLO under this userspace UDP shim (peak **50**) — treat as same-session measurement, not a capability claim. Absolute RPS is low because the shim delays every buffer/datagram.

### Architecture-sensitive

`compare-arch` (1-repeat; warmup 2s / measure 8s; c=8,16,32,64). Source: `windows-20260822-arch/`. Slow consumer = 256 KiB GET, client reads 16 KiB then sleeps 8 ms. Early response = 64 KiB POST, origin writes after the first 8 KiB. Duplex H2 = overlapping 64 KiB POST on H2 TLS↔H2 TLS. WebSocket = echo round-trips/sec on H1 TLS→H1 plain `/ws`. See [TWP vs YARP IO model](Performance-Profiling#user-content-twp-vs-yarp-io-model).

| Scenario | Client | Origin | TWP sustain | TWP peak | nginx sustain | nginx peak | YARP sustain | YARP peak |
|---|---|---|---:|---:|---:|---:|---:|---:|
| Slow consumer (256 KiB GET, throttled client read) | HTTP/1 · TLS | HTTP/1 · plain | **175** | **175** | 🥇 **203** | **203** | **196** | **196** |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/2 · TLS | HTTP/1 · plain | 🥇 **248** | **248** | **213** | **213** | 🥇 **248** | **248** |
| Slow consumer (256 KiB GET, throttled client read) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **248** | **248** | *Not possible* (no QUIC) | *Not possible* | 🥇 **248** | **248** |
| Early response (origin writes after first request chunk) | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **6,402** | **6,606** | **270** | **270** | **5,135** | **5,135** |
| Early response (origin writes after first request chunk) | HTTP/2 · TLS | HTTP/1 · plain | **2,938** | **3,330** | **117** | **141** | 🥇 **4,056** | **4,056** |
| Early response (origin writes after first request chunk) | HTTP/3 · QUIC | HTTP/1 · plain | 🥇 **1,794** | **1,794** | *Not possible* (no QUIC) | *Not possible* | **1,485** | **1,485** |
| Duplex (both directions live) | HTTP/2 · TLS | HTTP/2 · TLS | **9** | **590** | *Not possible* | *Not possible* | 🥇 **2,455** | **2,455** |
| Duplex (WebSocket / extended CONNECT) | HTTP/1 · TLS | HTTP/1 · plain | 🥇 **38,235** | **38,823** | **18,251** | **19,054** | **37,803** | **38,454** |

Slow consumer is sleep-bound (~16 × 8 ms per 256 KiB); H1/H2 sit in the same band. **H3 slow-consumer (2026-08-22):** fast path closed the origin socket for CL>16 KiB without `StreamBodyWriter` (`36d21f67`); re-measure `sustain0-verify/h3-slow/` matches YARP at **248** sustain. Early-response H1: TWP leads (~1.25× YARP) — sequential H1 still finishes the exchange quickly when the origin answers after 8 KiB. **H3 early-response (2026-08-22):** cool mean ≈ **1.21×** YARP after overlapping origin upload with `ReceiveResponse` / `StreamBodyWriter` (`fix-early-tls/`). Early-response H2 and duplex H2: YARP leads on heated matrix; TWP H2↔H2 duplex sustain **9** vs peak **590** (errors at higher concurrency) vs YARP **2,455**. WebSocket echo: TWP leads (~1.01× YARP); nginx/Windows same-OS only.

### TLS termination cost (H1 TLS → cleartext origin)

1-repeat. Source: `windows-20260820-quick/compare-tls-cost`.


| Workload                  | TWP sustain | TWP peak   | nginx sustain | nginx peak | YARP sustain  | YARP peak  |
| ------------------------- | ----------- | ---------- | ------------- | ---------- | ------------- | ---------- |
| Keep-alive · tiny GET     | **35,724**  | **39,386** | **17,148**    | **18,318** | 🥇 **39,905** | **39,905** |
| New-connection · tiny GET | **926**     | **926**    | **789**       | **800**    | 🥇 **1,088**  | **1,088**  |
| Keep-alive · 256 KiB GET  | **3,349**   | **3,349**  | **291**       | **299**    | 🥇 **3,916**  | **3,916**  |


### Local saturation control (laptop)

Same shape as [Performance § Saturation control](Performance#user-content-saturation-control); one OS = this laptop. Fill after cool `compare-saturation` (median of repeats; Memory/CPU at peak-RPS step).

```powershell
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-saturation
```

#### Block A — H1 plain

1-rep cool-ish laptop @ `0ff3673c` (`laptop-sat-memory-fix/`, 2026-08-24). Absolutes are local-only; prefer ratios.

| Arm | Generator | Sustain | Peak | % of origin-HttpClient | Memory (RSS) | CPU avg % |
|---|---|---:|---:|---:|---:|---:|
| origin-direct | dotnet-httpclient | **47,946** | **62,661** | **100%** | **58 MiB** | **32.2** |
| bare-reverse-http1 | dotnet-httpclient | **36,177** | **36,177** | **57.7%** | **57 MiB** | **35.4** |
| nginx-reverse-http1 | dotnet-httpclient | **18,208** | **19,436** | **31.0%** | **217 MiB** | 🥇 **12.1** |
| yarp-reverse-http1 | dotnet-httpclient | **29,592** | **34,703** | **55.4%** | **85 MiB** | **41.3** |
| twp-reverse-http1 | dotnet-httpclient | **34,061** | **34,061** | **54.4%** | 🥇 **81 MiB** | **39.4** |

#### Block B — H2 TLS→H1

Same run. **TWP Memory ~199 MiB** vs prior laptop multi-conn **~425 MiB** / CI **~848 MiB** — bag drain + H2→H1 lite wire; RPS still **1.04×** YARP.

| Arm | Generator | Sustain | Peak | ÷YARP | ÷nginx | Memory (RSS) | CPU avg % |
|---|---|---:|---:|---:|---:|---:|---:|
| nginx-reverse-http2 | dotnet-httpclient | **3,186** | **11,389** | **0.25×** | **1.00×** | **243 MiB** | 🥇 **11.4** |
| yarp-reverse-http2 | dotnet-httpclient | **45,269** | **45,269** | **1.00×** | **3.98×** | 🥇 **105 MiB** | **48.3** |
| twp-reverse-http2-cleartext | dotnet-httpclient | 🥇 **46,987** | **46,987** | **1.04×** | **4.13×** | **199 MiB** | **47.3** |

#### Block C — H3→H1

Same sequential run (thermal; treat ÷YARP cautiously vs cool pair).

| Arm | Generator | Sustain | Peak | ÷YARP | Memory (RSS) | CPU avg % |
|---|---|---:|---:|---:|---:|---:|
| yarp-reverse-http3-cleartext | dotnet-httpclient | 🥇 **28,101** | **28,101** | **1.00×** | 🥇 **172 MiB** | **45.4** |
| twp-reverse-http3-cleartext | dotnet-httpclient | **22,910** | **23,628** | **0.84×** | **198 MiB** | 🥇 **40.7** |

Laptop cool-ish A/B before bag/lite fix (2026-08-23, c=64, 8 s) — superseded by Block B once filled:

| Arm | Memory (RSS) | RPS |
|---|---:|---:|
| TWP H2→H1 (`EnableMultipleHttp2Connections=true`, default) | **425 MiB** | 41k |
| TWP H2→H1 (`TWP_RPS_SINGLE_HTTP2_CONNECTION=1`) | **367 MiB** | 32k |
| YARP H2→H1 (multi) | **104 MiB** | 41k |

## Editions (CLI / Plus stress)

Local Win smoke 2026-08-29 (`rps-ramp-20260829-104306.csv`): c=64, warmup 2s / measure 5s, **1** repeat — **not publishable**. Prefer ÷CLI ratios. **Superseded for publishable numbers** by GHA [33259699099](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33259699099) after terminate-lite middleware + JWT validate cache — see [Performance — Editions](Performance#user-content-editions-cli--plus--intercept) (JWT ~0.93×, CIDR/WAF/rate-limit ~0.98×, cache ~1.05×). Table below is the pre-fix smoke (JWT ~0.51×).

| Arm | Sustain RPS | Memory (RSS) | ÷CLI | Gate (then) |
|---|---:|---:|---:|---:|
| `twp-cli-reverse-http1` (baseline) | **34,623** | 114 MiB | **1.00×** | — |
| `twp-reverse-http1` (library) | **35,041** | 72 MiB | CLI÷lib **0.99×** | ≥0.80 |
| `twp-cli-reverse-http1-tls` | **24,059** | 140 MiB | TLS÷libTLS **0.80×** | ≥0.80 |
| `twp-cli-reverse-http1-route` | **36,092** | 118 MiB | **1.04×** | ≥0.90 |
| `twp-cli-plus-base-http1` | **36,596** | 120 MiB | **1.06×** | ≥0.90 |
| `twp-cli-plus-cache-http1` | **23,177** | 125 MiB | **0.67×** | ≥0.60 |
| `twp-cli-intercept-http1` | **25,603** | 124 MiB | **0.74×** | ≥0.65 |
| `twp-cli-plus-waf-http1` | **26,820** | 127 MiB | **0.78×** | ≥0.70 |
| `twp-cli-plus-cidr-http1` | **25,338** | 125 MiB | **0.73×** | ≥0.70 |
| `twp-cli-plus-jwt-http1` | **17,545** | 154 MiB | **0.51×** | ≥0.45 |
| `twp-cli-plus-ratelimit-http1` | **27,033** | 130 MiB | **0.78×** | ≥0.70 |
| `twp-cli-plus-resilience-http1` | **25,782** | 128 MiB | **0.75×** | ≥0.65 |
| `twp-cli-plus-discovery-file-http1` | **28,016** | 125 MiB | **0.81×** | ≥0.70 |
| `twp-cli-plus-metrics-scrape-http1` | **27,228** | 129 MiB | **0.79×** | ≥0.70 |
| `twp-cli-plus-cache-hit-http1` | **23,178** | 122 MiB | hit÷cold **1.00×** | ≥0.90 |
| `twp-cli-static-http1` | **53,068** | 117 MiB | **1.53×** | ≥0.85 |
| `twp-cli-logging-http1` | **33,218** | 120 MiB | **0.96×** | ≥0.90 |
| `twp-cli-lb-leasttime-http1` | **31,995** | 131 MiB | ÷route **0.89×** | ≥0.85 |
| `twp-cli-dialect-twp-http1` | **36,532** | 116 MiB | **1.06×** | ≥0.90 |

## Managed TLS on this PC

These rows are `TlsStream` against `SslStream` on this machine, not the laptop table above. Do not paste them onto [Performance](Performance).

| | |
| --- | --- |
| OS | Windows 11 (10.0.26300) |
| CPU | AMD Ryzen 5 7640HS, 6 cores / 12 threads |
| RAM | 13.8 GiB |
| SDK / runtime | .NET SDK 10.0.404, runtime 10.0.15 |
| Harness | BenchmarkDotNet 0.14.0, one warmup, 10 iterations. Three Release runs; the medians below are the median of the three run medians. The runner switched the power plan to High performance for the timed job and restored Balanced afterwards. |
| Handshake | ECDSA P-256, X25519, AES-128-GCM. Both peers are in one process. The certificate callback accepts the self-signed leaf. |

A ratio is managed throughput divided by platform throughput, from medians. Above 1.00 the managed stack is faster. The re-measurement on 2026-11-29 is after D2. Per-run JSON exports are in `src/Titanium.Tls/design/perf-baselines/local-windows/`.

| Cell | Platform median | Managed median | Ratio | Gate |
| --- | ---: | ---: | ---: | --- |
| Full handshake, loopback | 3.248 ms | 2.878 ms | 1.13 | 0.90, met |
| Full handshake, in-memory | 2.389 ms | 2.033 ms | 1.17 | 0.90, met |
| Resumed handshake, loopback | 3.227 ms | 1.544 ms | 2.09 | not a resumption gate: the platform cell was not faster than its full handshake |
| Resumed handshake, in-memory | 2.386 ms | 1.481 ms | 1.61 | same limit |
| 256 MiB, loopback, 16 KiB writes | 268.9 ms | 270.9 ms | 0.99 | 0.95 on the median; the 99.9% intervals overlap |
| 256 MiB, loopback, 64 KiB writes | 271.4 ms | 269.3 ms | 1.01 | 0.95, met |
| 256 MiB, in-memory, 16 KiB writes | 79.81 ms | 61.15 ms | 1.31 | 0.95 on the median |
| 256 MiB, in-memory, 64 KiB writes | 79.30 ms | 57.85 ms | 1.37 | 0.95 on the median |
| 100-byte exchange, loopback | 31.77 µs | 28.16 µs | 1.13 | within 3 percent, met |
| 1 KiB exchange, loopback | 32.37 µs | 29.87 µs | 1.08 | within 3 percent, met |
| 100-byte exchange, in-memory | 14.58 µs | 11.60 µs | 1.26 | within 3 percent, met |
| 1 KiB exchange, in-memory | 14.57 µs | 12.41 µs | 1.17 | within 3 percent, met |

The 2026-11-27 run of the same cells on the earlier tree had the two full handshakes at 0.75 and 0.69, so both gates that the first run missed now pass here. Those old exports are still in `src/Titanium.Tls/design/perf-baselines/` and are a record of that run, not of this one. Read the Windows handshake rows next to the linuxmini rows below before drawing a conclusion: the platform handshake on this PC is 2.7 times slower than the platform handshake on linuxmini, while the managed handshake is only 1.9 times slower, so most of the Windows win is the platform reference rather than the managed stack.

The platform resumed cell is not faster than its full handshake, so that row is a managed resume against a full platform handshake. The managed resume still offers `psk_dhe_ke`, so it still runs the key exchange. The second 16 KiB exchange allocates 0 bytes on the calling thread for both stacks. That probe is the synchronous API. A 256 MiB transfer still shows about 18 KB in the process-wide BenchmarkDotNet column. Loopback bulk sits on the socket; the in-memory rows are where the stacks separate. AES-256, an RSA leaf, and the hybrid group are not in this table: the managed client does not offer them.

One X25519 scalar multiplication on the High performance plan, 200 calls after one warmup, was 767 µs on the first run and 401 µs in the 2026-11-29 probe on the same plan. A managed-to-managed handshake calls the ladder for each side's public key and each side's agreement. Those calls were not timed inside the handshake, so the handshake ratios are not attributed to a ladder count. The portable ladder stays.

Idle connections use the in-memory pair, whose two 32 KiB pipes are in both GC figures. At 8,000 connections the managed GC heap was 961 KB each and the platform heap was 84 KB each. That was measured before D2. After D2 one handshake allocates 181400 bytes and does not reach the large object heap, and idle on this PC is 9834 managed bytes against about 20900 platform bytes. At 50,000 the earlier platform run finished and the earlier managed run ran out of memory; the 50,000 managed run was not repeated.

A burst of 200 handshakes, not 10,000, ran 32 quiet exchanges. The slowest sample was 47 ms on the platform and 93 ms on the managed stack. That sample is the maximum of 32, not a p99, and the 10,000-client storm was not run.

## Managed TLS on linuxmini

The same cells on linuxmini. Both peers are in one process, and the CPU governor was pinned to `performance` for the timed job and restored to `powersave` afterwards.

| | |
| --- | --- |
| OS | Ubuntu 26.04.1 LTS |
| CPU | AMD Ryzen 5 7640HS, 6 cores / 12 threads |
| RAM | 30.8 GB |
| SDK / runtime | .NET SDK 10.0.404, runtime 10.0.15 |
| Harness | BenchmarkDotNet 0.14.0, one warmup, 10 iterations. Three Release runs; the medians below are the median of the three run medians. |

Per-run JSON exports are in `src/Titanium.Tls/design/perf-baselines/linuxmini/`.

| Cell | Platform median | Managed median | Ratio | Gate |
| --- | ---: | ---: | ---: | --- |
| Full handshake, loopback | 1.214 ms | 1.145 ms | 1.06 | 0.90, met |
| Full handshake, in-memory | 981.7 µs | 913.9 µs | 1.07 | 0.90, met |
| Resumed handshake, loopback | 1.195 ms | 737.9 µs | 1.62 | platform did not resume |
| Resumed handshake, in-memory | 981.4 µs | 518.9 µs | 1.89 | platform did not resume |
| 256 MiB, loopback, 16 KiB writes | 176.5 ms | 163.2 ms | 1.08 | 0.95, met |
| 256 MiB, loopback, 64 KiB writes | 109.6 ms | 95.84 ms | 1.14 | unstable platform cell, see below |
| 256 MiB, in-memory, 16 KiB writes | 71.10 ms | 62.28 ms | 1.14 | 0.95, met |
| 256 MiB, in-memory, 64 KiB writes | 125.9 ms | 58.80 ms | 2.14 | unstable platform cell, see below |
| 100-byte exchange, loopback | 21.09 µs | 19.04 µs | 1.11 | within 3 percent, met |
| 1 KiB exchange, loopback | 21.45 µs | 20.14 µs | 1.07 | within 3 percent, met |
| 100-byte exchange, in-memory | 12.96 µs | 13.00 µs | 0.997 | within 3 percent, met |
| 1 KiB exchange, in-memory | 13.58 µs | 13.14 µs | 1.03 | within 3 percent, met |

These rows were re-measured on 2026-11-29 at `6f958907b`, after the managed field arithmetic, socket write batching, and QUIC changes recorded in `src/Titanium.Tls/design/PERF-PLAYBOOK.md` (three Release runs of the full suite). They replace the first run on the same machine, which read the full handshakes at 0.74 and 0.69, the resumed handshakes at 0.81 and 0.62, the loopback 64 KiB bulk at 0.68, and the in-memory 100-byte exchange at 0.97. The platform column moved by up to 15% between that run and this one on the same machine, so compare the ratios and not the absolute platform medians. and the managed cell does not, so the loopback 16 KiB row (1.06 in the first run) and the loopback 64 KiB row (0.68 in the first run) are one unstable platform reference rather than two facts. In the first run, across three main runs and three extra bulk-only runs, the platform 16 KiB medians were 115.4, 166.6, 166.1, 164.7, 166.0, and 165.5 ms while the managed medians stayed between 154.9 and 156.8 ms; the managed 64 KiB cell has since dropped from 155 ms to 96 ms because a socket stream now seals several records into one write. In-memory 16 KiB is the one bulk size where the platform is consistently ahead.

The platform resumed handshake is not faster than its own full handshake on this machine, so those two rows do not demonstrate a resumption win. The managed half does resume: the benchmark throws if `AcceptedResumption` is false.

## Managed TLS on macmini

The platform cells could not be measured on macmini. Every `SslStream` cell failed in setup with `PlatformNotSupportedException: The requested security protocol is not supported` from `System.Net.SslProtocolsValidation.ValidateContiguous`, because the harness asks for TLS 1.3 and the platform TLS provider on macOS 26.6.2 does not offer it. A standalone probe on that machine negotiated TLS 1.2 when neither side forced 1.3 and failed against an OpenSSL 3.5.9 `s_server -tls1_3`. The managed stack speaks only TLS 1.3, so a TLS 1.2 platform cell would not be a peer. Only managed medians are recorded here.

| | |
| --- | --- |
| OS | macOS 26.6.2 (25G83), Darwin 25.6.0 |
| CPU | Apple M1, 8 cores |
| RAM | 16 GB |
| SDK / runtime | .NET SDK 10.0.404, runtime 10.0.15, Arm64 |
| Harness | BenchmarkDotNet 0.14.0, one warmup, 10 iterations. Three Release runs; the medians below are the median of the three run medians. |

Per-run JSON exports are in `src/Titanium.Tls/design/perf-baselines/macmini/`.

| Cell | Managed median | Platform |
| --- | ---: | --- |
| Full handshake, loopback | 8.00 ms | not measured |
| Full handshake, in-memory | 7.70 ms | not measured |
| Resumed handshake, loopback | 0.833 ms | not measured |
| Resumed handshake, in-memory | 1.013 ms | not measured |
| 256 MiB, loopback, 16 KiB writes | 179.0 ms | not measured |
| 256 MiB, loopback, 64 KiB writes | 180.4 ms | not measured |
| 256 MiB, in-memory, 16 KiB writes | 150.8 ms | not measured |
| 256 MiB, in-memory, 64 KiB writes | 151.0 ms | not measured |
| 100-byte exchange, loopback | 88.46 µs | not measured |
| 1 KiB exchange, loopback | 89.21 µs | not measured |
| 100-byte exchange, in-memory | 23.09 µs | not measured |
| 1 KiB exchange, in-memory | 24.68 µs | not measured |


## Managed QUIC on linuxmini

These rows are the managed QUIC stack against System.Net.Quic on linuxmini. Both peers are in one process. This PC does not start a platform listener, so these numbers are not mixed with a Windows run. Do not paste them onto [Performance](Performance).

| | |
| --- | --- |
| OS | Ubuntu 26.04.1 LTS |
| CPU | AMD Ryzen 5 7640HS, 6 cores / 12 threads |
| RAM | 30.8 GB |
| SDK / runtime | .NET SDK 10.0.404, runtime 10.0.15 |
| Harness | BenchmarkDotNet 0.14.0, one warmup, 10 iterations, one invocation, one launch. Three Release runs; the medians below are the median of the three run medians. The runner switched the CPU governor to performance for the timed job and restored powersave afterwards. |
| Handshake | ECDSA P-256, X25519, AES-128-GCM, ALPN `test`. The certificate callback accepts the self-signed leaf. One bidirectional stream. A second stream is rejected. |

A ratio is managed throughput divided by platform throughput, from medians. Above 1.00 the managed stack is faster. BenchmarkDotNet's Error column is half the width of the 99.9% confidence interval of the mean. Per-run JSON exports are in `src/Titanium.Quic/design/perf-baselines/linuxmini/`.

The platform half is a `libmsquic` 2.6.4 build extracted under `~/opt/msquic/extract`, reached with `LD_LIBRARY_PATH` and `TITANIUM_QUIC_PLATFORM_LISTENER=1`. It is not a system package, and `QuicConnection.IsSupported` is false without it.

| Cell | Platform median | Managed median | Ratio | Gate |
| --- | ---: | ---: | ---: | --- |
| Handshake, loopback | 1.847 ms | 1.260 ms | 1.47 | 0.90, met |
| 100-byte exchange, 50 on one stream | 42.27 µs | 35.46 µs | 1.19 | 0.90, met; 0.98 parity floor, met |
| 64 KiB, loopback, 8 KiB writes | 141.3 µs | 315.8 µs | 0.45 | recorded; no portable numeric gate; below the 0.98 parity floor |

These rows were re-measured on 2026-11-30 at `92611a08d` (three Release runs, the median of the run medians), after the QUIC datagram path redesign recorded under "QUIC datagram path redesign" in `src/Titanium.Tls/design/PERF-PLAYBOOK.md`: the listener takes the queued datagrams of one wake as a batch (one `recvmmsg` that keeps each datagram's source address), sends and wakes readers once per connection per batch, acknowledges a batch once, and sends a flight whose last datagram is shorter as one segmented send. The 64 KiB bulk managed median moved from 744.5 µs (the same tree before the redesign, measured in the same session) to 315.8 µs, and the ratio from 0.20 to 0.45; a second set of three runs on the same code read 324.7 µs against 127.8 µs (0.39). It still fails the 0.98 floor. The platform bulk median moved between 112.4 and 166.1 µs across the three runs. Per 64 KiB transfer the listener now wakes 2.5 times (it woke 66 times) and takes 25 datagrams per wake. The remaining cost is about 5.6 µs per datagram against 2.5 µs for the platform stack, and the managed arm allocates about 229 KB per transfer against 69 KB. The handshake and the 100-byte exchange did not regress (steady-state probe: 100-byte +0.9%, inside the noise of the machine).

The re-measurement before that one, on 2026-11-29 at `1715273f4` (three Release runs), came after the fully optimized datagram path (PQ9) and the 64 KiB application flight cap (PQ11) recorded in `src/Titanium.Tls/design/PERF-PLAYBOOK.md`. The small exchange moved from 0.95 to 1.20 because the benchmark cell runs for about 30 ms after setup and so measured tier-0 code; the bulk cell is still at 0.20 and is bound by the receive loop's per-datagram cost. The paragraph that follows describes the run at `6f958907b`, which is the one before those two entries.

The earlier re-measurement on 2026-11-29 at `6f958907b`, after the sent-number ranges, the delayed acknowledgement, and the AES-NI header-protection mask recorded in `src/Titanium.Tls/design/PERF-PLAYBOOK.md`. The handshake passes at 1.46, the small exchange is at 0.95 (intervals overlap, below the 0.98 parity floor), and the 64 KiB bulk is at 0.19. The platform bulk cell moved between 124.8, 166.1, and 174.6 µs across the three runs. A profile of the small exchange shows no product frame above 0.5% of samples; the bulk cell costs about 16 µs per datagram against about 3 µs on the platform stack, a per-datagram receive and thread-hop cost that needs a different receive loop. The paragraphs below describe the earlier run at `4ddf70612`, which is after D3 and D4. The first run of these cells recorded handshake 0.355, small 0.306, and bulk 0.012; D3 then re-measured handshake 0.661, small 0.434, and bulk 0.068. The handshake and bulk rows have moved by roughly the same amount twice, and the small row moved from 0.434 to 0.35 between the D3 run and this one, so the small cell is the one whose direction is not settled.

The platform bulk cell moved between 112.2, 201.1, and 129.6 µs across the three runs, so its median carries little weight against a managed cell that held 1.717 to 2.016 ms. Allocation per operation is 66 to 68 KB platform and 354 to 357 KB managed for bulk, 110 to 111 KB against 166 to 169 KB for the handshake, and 66 KB against 71 KB for the small exchange.

## Managed QUIC on this PC and on macmini

macmini has no platform QUIC listener, so its cells are managed-only with no ratio. This PC ran the platform listener for the 2026-11-30 re-measurement (`TITANIUM_QUIC_PLATFORM_LISTENER=1`, the platform arm on the same `System.Net.Quic`), so it carries a ratio. They are here so a reader can see the managed stack's own numbers on three machines.

| | This PC | macmini |
| --- | --- | --- |
| OS | Windows 11 (10.0.26300) | macOS 26.6.2 (25G83) |
| CPU | AMD Ryzen 5 7640HS | Apple M1, 8 cores |
| Handshake, loopback | 2.288 ms managed, 4.376 ms platform (ratio 1.91) | 9.63 ms |
| 100-byte exchange, 50 on one stream | 67.8 µs managed, 87.9 µs platform (ratio 1.30) | 118.9 µs |
| 64 KiB, loopback, 8 KiB writes | 863.4 µs managed, 349.5 µs platform (ratio 0.41) | 1.408 ms |

These cells were re-measured on 2026-11-30 at `92611a08d`, three Release runs, median of the run medians, after the datagram path redesign in `src/Titanium.Tls/design/PERF-PLAYBOOK.md`. Before it, this PC's managed cells were 3.878 ms, 160.8 µs, and 2.692 ms, and macmini's were 12.53 ms, 184.9 µs, and 2.815 ms, so the portable path (the plain socket receive, with no batch call) did not regress on either machine; the 64 KiB cell is 3.1 times faster on this PC and 2.0 times faster on macmini. The Windows ratio at 64 KiB (0.41) fails the 0.98 floor like linuxmini's. The macmini rows are the portable path only: the batch read and the segmented send are Linux calls inside `Titanium.Quic.UdpOffload`, and the listener there takes a datagram that is already queued without a second wait.

Earlier managed-only exports are in `src/Titanium.Quic/design/perf-baselines/local-windows/` and `src/Titanium.Quic/design/perf-baselines/macmini/`. The macmini handshake cell is wide (10.03 to 13.58 ms across runs) and the machine carries background window-server work, so treat that row as coarse.

The handshake cell is connect, accept, and close, five times per invoke, and the median is one handshake. It does not open a stream. The small cell is fifty 100-byte echoes on the one bidirectional stream, and the median is one echo. The bulk cell is one 64 KiB transfer on a connection opened before the timed loop. The managed stream window is 1 MiB and is not raised, so the repeated cell stays at 64 KiB: one jitting call, one warmup, and ten iterations fit in that window.

The older rows that this section used to carry — handshake 0.355, small 0.306, bulk 0.012, and a batch-send row at 0.010 measured after the loopback probe accepted `sendmmsg` — were 2026-11-27 numbers on a tree before D3 and D4, and the earlier exports are still in the parent folder for that record. They are not the current state and the gates they missed were not lowered. The managed bulk row that used to allocate about 136 MiB to move 64 KiB now allocates about 355 KB, and the batch-send row's 139 MiB is gone with it: the send path batches and frames in place rather than building an array per datagram.

The managed Error columns are 15 to 23 µs for the handshake, 2.9 to 4.8 µs for the small cell, and 89 to 168 µs for the bulk cell, against 22 to 38 µs, 0.4 to 2.3 µs, and 7 to 18 µs on the platform side. The small-cell iterations are still shorter than BenchmarkDotNet's 100 ms guidance and the gates stay where they are.
