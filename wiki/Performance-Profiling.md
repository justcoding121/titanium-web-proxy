> **For contributors** — techniques used to find throughput hotspots; not required reading for operators or .NET library users.

How the throughput hotspots behind the numbers on the [Performance](Performance) page were found. This page documents the techniques and tools so future performance work (or a regression hunt) can follow the same playbook instead of rediscovering it. Everything here was used in the 2026 pass that took the HTTP/2 bridge arms from ~6× behind the managed reverse peer to parity-or-close.

## Contents

- [The measurement harness](#user-content-the-measurement-harness)
- [Controlling measurement noise](#user-content-controlling-measurement-noise)
- [Laptop result tables](#user-content-laptop-result-tables)
- [Technique 1: concurrency sweep as a shape test](#user-content-technique-1-concurrency-sweep-as-a-shape-test)
- [Memory (RSS) — H2→H1 vs H1 / H3](#user-content-memory-rss--h2h1-vs-h1--h3)
- [Technique 2: async dumps — find where requests wait](#user-content-technique-2-async-dumps--find-where-requests-wait)
- [Technique 3: per-stage latency decomposition](#user-content-technique-3-per-stage-latency-decomposition)
- [Technique 4: CPU sampling](#user-content-technique-4-cpu-sampling)
- [Technique 5: reference-source comparison](#user-content-technique-5-reference-source-comparison)
- [nginx portable takeaways](#user-content-nginx-portable-takeaways)
- [TWP vs YARP IO model](#user-content-twp-vs-yarp-io-model)
- [Case studies: symptom → tool → root cause → fix](#user-content-case-studies-symptom--tool--root-cause--fix)
- [Linux C# limit ledger](#user-content-linux-c-limit-ledger)
- [Guardrails while optimizing](#user-content-guardrails-while-optimizing)
- [Checklist](#user-content-checklist)

## The measurement harness

All throughput work starts from [RpsLoadProbe](https://github.com/justcoding121/titanium-web-proxy/tree/develop/tools/RpsLoadProbe):

- Each **arm** is one topology: client protocol × origin protocol × TLS/cleartext × reverse/MITM (e.g. `twp-reverse-http2-cleartext` = H2 TLS client → H2→H1 bridge → cleartext H1 origin).
- Every TWP arm has a **control arm** — the managed reverse peer (and the native reverse peer where it can run the path) hosting the *identical* workload in the same session, so both sides see the same machine state.
- Every `--ramp` arm is **three OS processes** (parent load generator + origin child + proxy child) with a parent-seeded loopback CA (`TWP_RPS_CERT_DIR`). Combined `--serve` is debug-only. Absolute RPS from older combined TLS/QUIC-origin cells is not comparable to split runs — prefer TWP÷peer ratios.
- The probe **ramps concurrency** (typically c=8→64) and reports **sustainable RPS**: the last concurrency step that still met the error-rate and p99-latency SLO. A ramp that grows RPS but blows p99 is a queue, not throughput.
- Results land in timestamped CSVs under `tools/RpsLoadProbe/results/`. Publishable [Performance](Performance) tables cite **GitHub Actions** run IDs (median of 3 on matched 4 vCPU / 16 GiB runners). Cool paired A/B on a laptop proves a win before CI re-measure; result tables live on [Performance Local Lab](Performance-Local-Lab).

```powershell
# one suite
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-bridges
# one arm, custom ramp (apphost, not `dotnet <dll>` — the child processes re-exec the host)
tools/RpsLoadProbe/bin/Release/net10.0/RpsLoadProbe.exe --ramp --mode reverse-http2-cleartext `
  --concurrency 8,16,32,64 --warmup-sec 2 --duration-sec 5 --results-dir tools/RpsLoadProbe/results
```

## Controlling measurement noise

On a laptop, thermal throttling dominates everything else: the *same* arm measured 23k, 11k, and 51k RPS in one afternoon depending on accumulated heat. Rules that kept conclusions honest:

- **Compare only within one back-to-back session.** Never compare a number from this run against a number from an hour ago.
- **Prefer TWP÷peer ratios over absolutes.** The control arm soaks up the same throttling.
- **For a targeted A/B question, run the two arms paired**: cooldown (~2 min idle), arm A, arm B immediately after — and alternate which goes first across repeats so heat bias cancels. This is how "MITM costs 0.65–0.75× of its reverse twin, and the delta is purely the extra origin TLS leg" was established: the two probe arms differ by exactly one flag (`ForwardCleartext`).
- If an arm's ratio looks newly bad, **re-measure before profiling** — several "regressions" were heat.
- **Gate before publishing:** optimize against cool paired ratios on the [local lab](Performance-Local-Lab). After a cool win, re-measure on matched Windows+Linux GHA (`workflow_dispatch` [RPS saturation](https://github.com/justcoding121/titanium-web-proxy/actions/workflows/rps-saturation.yml)). For wiki-grade `compare-product` / bodies / arch, dispatch **comparison-group** `arm_shard` partitions (`1/3`…`3/3`, etc.) on the **same SHA**, then paste with `-RunIds` / multi-run heavier union. Prefer TWP÷peer ratios; do not mix absolute RPS across shards.

## Laptop result tables

Laptop High-perf / cool-paired RPS tables and local saturation Blocks A/B/C live on **[Performance Local Lab](Performance-Local-Lab)**. This page keeps the playbook only.

## Technique 1: concurrency sweep as a shape test

Cheapest tool with the highest information density. Run the arm at c=1 and at c=64 and look at the *shape*, before reaching for any profiler:


| Observation                                                  | Meaning                                                                                                               |
| ------------------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------- |
| Slow at c=1 and c=64 by the same factor                      | Per-request cost (allocations, crypto, syscalls) — go CPU-profile it                                                  |
| **Faster** at c=1 but flatlines while the control arm scales | A **serialization point** — something processes streams one at a time; profilers of per-request cost will mislead you |
| Scales to a cliff, then errors/SLO failures                  | Resource exhaustion or a convoy (locks, pool limits, flow-control windows)                                            |


The h2c→H1 bridge showed the second shape: TWP *beat* the managed reverse peer at c=1 (6,425 vs 5,449 RPS) but flatlined at ~22k while the managed reverse peer scaled to 46k. That single observation eliminated allocation work, `System.IO.Pipelines`, and syscall efficiency as hypotheses and said "find the serial section."

## Memory (RSS) — H2→H1 vs H1 / H3

### Technique: connection-scoped Task retention + H2 bridge lite wire

Tools already on this page (cool A/B, concurrency sweep, `dumpasync`, stage timing) find **where time burns**. Memory gaps need the harness **RSS sampler** plus heap confirmation:

```powershell
# Saturation / matrix CSV columns (every measure step):
#   proxy_rss_peak_bytes, proxy_cpu_avg_pct
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-saturation

# Optional heap confirm under H2→H1 load (Full dump):
dotnet-gcdump collect -p <proxy PID>
# or: dotnet-dump collect -p <proxy PID> --type Full → dumpheap -stat
```

**Root causes (H2→H1 ≫ YARP Memory while RPS ≈ parity):**

1. **`PendingSynthetics` / `PendingFinalizations`** retained completed `Task`s for the life of each client H2 connection (`ConcurrentBag` never removed). Fixed with **`Http2PendingWork`** (remove-on-complete tracker) — connection-scoped retention, not a process-immortal leak.
2. **Per-stream `SessionEventArgs`** on H2→H1 / H2→H3 even when `IsFastPath` (H1 keep-alive uses `ResetForKeepAlive`; H3 inbound already had `H3H2FastForward`). Mitigated with **warm `TryRentPooled` + `HeaderBuilder` wire** on interception-off bodiless H2→H1 (H3→H1 analogue) and IsFastPath skips on H2→H3.
3. Custom H2 stack per client connection vs Kestrel pooled streams (residual).
4. H3→H1 residual also includes **MsQuic / QUIC connection pool** cost vs YARP’s Kestrel QUIC stack — not a tiny session-lite leftover.
5. **Not** the 768 KiB flow-control windows — advertised credit, not tiny-GET buffers. **Do not** force single H2 connection (or other single-connection env knobs) to game RSS (laptop A/B: −14% RSS / −23% RPS).

**Keep / revert for new lites:** cool-measure Memory + ÷YARP RPS; revert the lite if Memory is no better (within noise) **or** RPS regresses. Bag tracker is RPS-neutral retention — keep regardless.

**Residual after bag + lite + `ClientSyntheticStreams`** (GHA `compare-saturation` @ `571b6fba` — [32724323848](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32724323848); same numbers in [Saturation control](Performance#user-content-saturation-control) Blocks B/C):

| Arm | OS | TWP RSS | YARP RSS | ÷YARP |
|---|---|---:|---:|---:|
| H2→H1 (`twp-reverse-http2-cleartext`) | Windows | **95** MiB | **92** MiB | **~1.04×** |
| H2→H1 | Linux | **119** MiB | **120** MiB | **~0.99×** |
| H3→H1 (`twp-reverse-http3-cleartext`) | Windows | **169** MiB | **156** MiB | **~1.08×** |
| H3→H1 | Linux | **269** MiB | **182** MiB | **~1.48×** |

Pre-PendingWork saturation was ~5–9× YARP on H2→H1 (~848 / ~626 MiB). Pre-syntheticStreams Block B was ~1.6× / ~1.9×. RPS still leads YARP on both arms.

**Decode-time `SessionEventArgs` skip (tried → reverted, **laptop-only**):** H3-class defer of `sessionFactory()` until after HPACK on NullOrigin bridges (lite GET/HEAD/DELETE/OPTIONS + END_STREAM → Request bag + Response-only emit). Cool paired A/B after dispatch-order fix: ÷YARP RPS ~**1.05×** (no regression) but Memory **flat** vs prior lite-wire residual (~211 MiB TWP vs ~127 MiB YARP on laptop ≈ **1.65×**, same band as CI **~1.6×** / local lab ~199 MiB). First dispatch shape that awaited prior stream before starting the lite task capped multiplex (~0.5× YARP) — fixed before the keep decision. **Reverted** per keep/revert (Memory not past noise).

### Windows Memory audit (2026-08-24) — synthetic-stream registry leak

Systematic Windows reverse inventory (published TWP RSS > YARP) ranked H2→H1 arms worst (~2.1–2.2×). Cool `dotnet-gcdump` / `dumpheap` on `reverse-http2-cleartext` @ c=64 showed:

- RSS gap mostly **outside** managed GC heap (~244 MiB RSS vs ~17 MiB GC for TWP; YARP ~125 / ~5 MiB).
- Actionable managed leak: `ConcurrentDictionary<int, byte>+Node` **~225k** entries / ~14 MiB — `syntheticStreams` in `Http2Helper.CopyHttp2FrameAsync` `TryAdd` on every NullOrigin / synthetic stream and **never removed** on keep-alive multiplex (stream ids grow forever).

**Fix (kept):** wire `Http2ConnectionState.ClientSyntheticStreams` and clear via `TryTakeStream` / `RemoveStream` on all stream-exit paths (H2 helper, H2→H1 / H2→H3 bridges).

**Cool laptop A/B after fix** (`mem-audit-post-synth-fix`, c=64):

| Arm | TWP RSS | YARP RSS | ÷YARP Mem | ÷YARP RPS |
|---|---:|---:|---:|---:|
| H2 TLS→H1 | **132** MiB | **114** MiB | **~1.16×** | **~1.20×** (41.3k / 34.5k) |
| h2c→H1 | **105** MiB | **93** MiB | **~1.13×** | **~1.07×** (47.6k / 44.6k) |
| H2 TLS→H3 | **139** MiB | **124** MiB | **~1.12×** | **~1.26×** (20.3k / 16.1k) |
| h2c→H3 | **113** MiB | **119** MiB | **~0.95×** | **~1.10×** (21.1k / 19.1k) |

GC heap post-fix ~5.4 MiB; `VolatileNode<int,byte>[]` collapsed to one table (~0.6 MiB) with no Node storm. **GHA paste @ `571b6fba`:** Win H2→H1 Memory ÷YARP ~**1.04×** (95 / 92 MiB); Linux ~**0.99×**. H2→H3 / h2c→H3 cool re-measure ≤~1.2× Memory ÷YARP — **no further dig** on those arms (same keep).

Harness: `tools/RpsLoadProbe/profile-memory-arm.ps1` (mid-measure gcdump + Heap dump). Linux: `Dockerfile.mem-profile` + `profile-memory-arm.sh` in Docker with `libmsquic` (diagnosis only — publishable numbers stay GHA).

**H3→H1 cool re-measure (same session, `mem-audit-h3h1-post-synth`):** TWP **183** MiB / YARP **169** MiB ≈ **1.08×** Memory ÷YARP (RPS ~10.2k / ~6.4k — YARP soft on this box). GC heaps ~10 / ~9 MiB; no unbounded dict Node storm. Published CI was ~**1.57×** — laptop gap is already under the **≥1.3×** dig gate; residual treated as MsQuic / structural. **No H3 Memory code change** this pass; confirm with GHA Block C paste.

### Unjustified Memory dig gate (post-syntheticStreams)

Skip treating Memory alone. From published reverse matrices, **dig** only when:

- Memory÷YARP > **1.05**, **and**
- Memory÷YARP > RPS÷YARP (RSS tax without matching throughput lead, or RPS behind).

Otherwise Memory is at parity or justified by higher RPS. Do not close gaps as “YARP/Kestrel is leaner” — both are managed C#; attribute TWP-owned retention / pool / buffer causes.

| Pri | OS | Arm | Mem÷YARP | RPS÷YARP | Dig? |
|---|---|---|---:|---:|---|
| P0 | Linux | H3→H1 | **1.49×** | **1.15×** | Yes — largest excess |
| P0 | Windows | H3→H1 | **1.09×** | **0.95×** | Yes — more RSS and slower |
| P1 | Linux | H3→H2 | **1.28×** | **1.14×** | Yes |
| P1 | Windows | H1→H2 | **1.17×** | **1.03×** | Yes |
| P2 | Windows | H3→H2 | **1.20×** | **1.14×** | Marginal; after P0/P1 |

Out of scope when Mem ≤1.05 or Mem ≤ RPS: H2→H1, h2c→H1, H2→H3, h2c→H3, H3→H3, same-protocol H2↔H2.

```powershell
# Windows mid-measure dump
pwsh tools/RpsLoadProbe/profile-memory-arm.ps1 -Mode reverse-http3-cleartext -Concurrency 64 -SkipBuild

# Linux (Docker + libmsquic) — build once, then:
docker build -f tools/RpsLoadProbe/Dockerfile.mem-profile -t twp-mem-linux tools/RpsLoadProbe
docker run --rm --entrypoint /bin/bash --cap-add=SYS_PTRACE --security-opt seccomp=unconfined `
  -v ${PWD}:/src -w /src -v ${PWD}/tools/RpsLoadProbe/results:/out `
  twp-mem-linux -c "sed -i 's/\r$//' /src/tools/RpsLoadProbe/profile-memory-arm.sh && bash /src/tools/RpsLoadProbe/profile-memory-arm.sh reverse-http3-cleartext"
```

**KEEP — inbound H3 `ConcurrentBag<Task>` → `Http2PendingWork`:** same defect class as the H2 bag. Mid-measure Win H3→H1 GC ~13 MiB with large `Task[]` segments → post-fix ~3.4 MiB / peak RSS **~108** MiB vs YARP **~162** (~**0.67×** Memory ÷YARP; RPS soft vs YARP on that cool pair). Linux Docker (diagnosis only): TWP **~142** / YARP **~209** MiB. Control-stream `ReturnPayload` also landed. Cool secondary after keep: H3→H2 Mem ÷YARP **~0.72×**; H1→H2 Mem **~1.09×** but RPS **~1.51×** → skip dig. **GHA @ `f9769503`:** sat Block C Win **0.79×** Mem / **1.12×** RPS; Linux **0.77×** / **1.07×** — KEEP. Bridges H3→H1 Win **0.69×** Mem / **1.02×** RPS.

**Remaining (Mem÷YARP > 1.05 and Mem > RPS) after that KEEP:**

| Pri | OS | Arm | Mem÷YARP | RPS÷YARP | Notes |
|---|---|---|---:|---:|---|
| P1 | Win | H1→H2 | **1.12×** | **1.02×** | Extra origin TLS+H2 sessions vs YARP’s one; **Offer-only-when-empty reverted** (cool RPS 0.74× YARP) — next: skip live seed when pool already has capacity, not discard all seeds |
| P1 | Lin | H1→H2 | **1.08×** | **1.03×** | Same shape |
| P2 | Win | h2c→H1 | **1.10×** | **1.07×** | Soft; re-check after H1→H2 |
| P2 | Win | h2c→H3 | **1.09×** | **1.04×** | Soft |
| P2 | Win | H2→H1 | **1.10×** | **1.05–1.14×** | Sat Mem>RPS; bridges Mem≤RPS — watch |

RPS not beating YARP: Win H1→H3 ~**1.00×** (Memory already **0.89×**). H3→H3 TWP not in `compare-bridges` (YARP control only) — prior paste.

## nginx portable takeaways

Dig through nginx `src/http` (proxy + upstream keepalive), `src/event`, and `src/core` for reverse-proxy ideas that travel to a managed single-process proxy. Named mappings only — do not port the process model.

| nginx idea | Where | TWP analogue | Now? |
|---|---|---|---|
| Upstream keepalive cache (`keepalive N` → `max_cached`) | `ngx_http_upstream_keepalive_module.c` | `MaxCachedConnections` / `MaxCachedConnectionsPerHost` (already have) | **Done** — no further cut |
| `proxy_buffering` on/off (buffer vs non-buffered upstream→client) | `ngx_http_upstream.c` (`u->buffering`, non-buffered handlers) | Sequential half-duplex session vs duplex pumps (`StreamCopier`-style / WebSocket dual copy / bridge body channels) | **Already shaped** — see [TWP vs YARP IO model](#user-content-twp-vs-yarp-io-model); no new toggle |
| Write coalesce + `sendfile` / `writev` chain | `ngx_output_chain.c`, `ngx_writev_chain.c` (“coalesce the neighbouring bufs”) | `Http2FrameWriter` coalesce budget (already have); H1 is already buffered `HttpStream` writes | **Done** for H2; H1 not a syscall-storm residual |
| `worker_processes` + `accept_mutex` | `nginx.c` / `ngx_event_accept.c` | N/A — native multi-process fan-out; TWP is one managed process + thread pool | **N/A** — do not fake workers for RSS/RPS games |

**Concrete managed cut worth trying now:** **N/A** for new session-lites. Portable lessons are already landed or process-model only. Decode-time H2 session skip was **reverted**; the Windows Memory audit then found and **kept** the `syntheticStreams` registry leak fix (see [Memory (RSS)](#user-content-memory-rss--h2h1-vs-h1--h3)). Next dig is residual native RSS / MsQuic after GHA re-measure.

## Technique 2: async dumps — find where requests wait

CPU profilers show where cycles burn; under async I/O the bottleneck is usually where requests **park**. Capture the async state machine population under load:

```powershell
# must be a Full dump; a mini dump lacks the heap metadata dumpasync needs
dotnet-dump collect -p <proxy PID> --type Full
dotnet-dump analyze <dump file>
> dumpasync --stats
```

Read the histogram of parked continuations. In the bridge investigation, hundreds of in-flight requests were parked in synthetic-response emission waiting on one `SemaphoreSlim` (the client write lock) — a classic convoy, with the side signature of high *system* CPU from many tiny socket writes. The fix (a dedicated per-direction frame writer draining a channel and coalescing up to 32 frames / 32 KB per socket write, `Http2FrameWriter`) was worth 3.4× on that arm.

## Technique 3: per-stage latency decomposition

When internal work looks fast but clients still see high latency, decompose the request path. TWP already captures per-request milestones when `EnableRequestTimingCapture` is set (see [Request timing](Home#user-content-request-timing)); RpsLoadProbe has an opt-in collector that aggregates them under load:

```powershell
# any non-empty value enables; a path (length > 1) writes reports to that file
$env:TWP_RPS_STAGE_TIMING = "C:\temp\stage-timing.log"
```

`StageTimingCollector` subscribes to `AfterResponse`, buckets `HttpRequestTiming` durations (client read, connection wait, request send, TTFB, delivery, total), and prints p50/p90/p99 per stage every 20 s. Subscribing to `AfterResponse` disables the no-interception fast path, so this must stay out of publishable runs.

The decisive read: the internal pipeline showed **p50 87 µs** per request while clients observed **p50 2.6 ms** — so ~2.5 ms of queueing happened *before* a stream entered the instrumented pipeline. That pointed at the per-connection HTTP/2 frame loop, which was running each stream's BeforeRequest handler prefix inline (~44 µs per HEADERS frame), capping any single client connection at ~22k streams/s regardless of concurrency. Starting the handler on the thread pool from the already-ordered dispatch task took the arm from 22k to 47k RPS.

The same collector separates "proxy is slow" from "origin leg is slow": on the H1→H2 bridge, TTFB was 240 µs at c=8 but 1,830 µs at c=64 with barely more RPS — the signature of CPU saturation, not another serial section.

## Technique 4: CPU sampling

For arms where the sweep says "per-request cost" or "saturation," attach the sampler during a long window (the ramp's default 5–7 s steps are too short to attach; use a 150 s single-concurrency run):

```powershell
tools/RpsLoadProbe/bin/Release/net10.0/RpsLoadProbe.exe --ramp --mode <arm> --concurrency 64 `
  --warmup-sec 2 --duration-sec 150 --results-dir tools/RpsLoadProbe/results/profiling
# ramp logs print: attach: split origin pid=… proxy pid=…
# in a second shell:
dotnet-dump collect -p <proxy PID> --type Full
dotnet-trace collect -p <proxy PID> --profile dotnet-sampled-thread-time --duration 00:00:25
```

This is a *confirmation* tool more than a discovery tool here: it confirmed the residual H1→H2 gap after origin-connection sharing is still whole-box cost (dual TLS legs plus the per-request session pipeline). Sharing lifted the arm from **0.33× to 0.53×** peer at c=32 (`rps-ramp-20260818-130040` / `130112`); cool re-measure after grow-at-4 stayed ~**0.51×** (`profile-baseline` / `profile-post-fix`). TTFB still rises with concurrency. At c=32 dumpasync showed **8** origin `ReadLoopAsync` instances (pool already spreading) plus `Monitor` / `SslStream` in the sampled stacks — not a single-conn convoy. Honest remainder: dual-TLS + session cost on this 8-thread box.

## Technique 5: reference-source comparison

When a comparable managed reverse peer is faster, read its source to answer **named hypotheses** — not to port its architecture. Two examples from this pass:

- *"Does the reference .NET server stack tune `MAX_CONCURRENT_STREAMS` dynamically?"* No — it opens additional origin connections when the stream limit is hit. TWP replicated the behavior within its own design (`Http2OriginRelayPool`).
- *"Is `System.IO.Pipelines` the advantage?"* No — TWP's buffered `HttpStream` already amortizes socket reads to one syscall per buffer drain; the memcpy `ReadOnlySequence` would remove costs ~0.02% of a request, and the TLS decrypt copy exists in both models (`SslStream` cannot produce a `ReadOnlySequence`; the reference .NET server stack copies decrypted bytes into its Pipe too). Measured support: H1 arms at parity, and TWP's c=1 latency *lower* than the managed reverse peer's. The layering difference is real; it is not why the tiny-GET tables look the way they do — see [TWP vs YARP IO model](#user-content-twp-vs-yarp-io-model).
- *"When does the managed reverse peer open another origin H2 connection?"* [`ForwarderHttpClientFactory`](https://github.com/microsoft/reverse-proxy) sets `EnableMultipleHttp2Connections = true` by default — SocketsHttpHandler grows sessions under stream pressure. TWP's `PoolGrowActiveStreamThreshold` is the analogous dial (lowered 16→4 after profiling).

## TWP vs YARP IO model

Architecture context for future gap hunts — **not** a root-cause claim. YARP sits between Kestrel (`System.IO.Pipelines` on the inbound connection) and `SocketsHttpHandler`, with `HttpForwarder` / `StreamCopier` able to run request and response pumps at once. TWP's classic HTTP/1 session is one async state machine: send request, copy request body, wait for response, copy response body (`HandleHttpSessionRequest` / `CopyBodyAsync`). That is leaner for half-duplex HTTP, which is most of the RPS probe.

Do not over-count the tax:

- Kestrel's transport read/write loops are mostly **per connection**, not four new tasks per tiny GET. Concurrent copiers matter when there is a body or true duplex.
- Extra `Task`s are extra continuations, not extra OS threads. Both stacks yield on I/O.
- TWP H2/H3 is already multi-task (frame intake, `Http2FrameWriter`, per-stream dispatch, origin read loops). WebSockets already run two `CopyToAsync` relays (`TcpHelper.SendRawTap`). The "one worker" story is H1 request/response, not the whole product.
- A pipe's real win is a **bounded buffer between stages** (writer pauses when the reader is slow). `await WriteAsync` in a copy loop already stalls the next read. TWP already has `BoundedBodyPipe` and bounded H2→H1 DATA channels (`FullMode = Wait`).

YARP inherits better *insurance* for slow consumers, protocol-edge bridging, and full-duplex (gRPC / streaming POST / response-starts-early) because those behaviors come with Kestrel + the forwarder. That is a workload preference, not a ceiling. Match it locally without becoming YARP:

| Workload | Do | Do not |
|---|---|---|
| Tiny-GET / H1 POST | Keep the sequential session. It already wins or ties. | Put a pipe + two copiers under every request. |
| Slow consumer / lossy H1 | Bound the origin→client copy; keep frame-writer coalesce. | Blame "missing Kestrel" before measuring buffer/backpressure. |
| Protocol bridges | Keep the direct bridges; fix unfinished paths (e.g. H3 POST sustain 0). | Port Kestrel for speed — several bridges already lead YARP. |
| True duplex | Start both pumps while both directions are live (same pattern as WebSockets / H2 compressed-relay send+receive). | Force one linear H1-style task to own a bidirectional stream; rewrite H2↔H2 as Kestrel+`StreamCopier` for one cell. |

Remaining YARP-led cells in this pass (H2 POST at c=32, some 256 KiB bodies, lossy H1) were named as multiplex/shared-writer, copy/syscall/coalesce, or buffer-vs-delay — not "we lack pipelines." nginx still leads both on Linux H1; if there is a hard ceiling it is managed C# vs native, not TWP vs pipes.

The [architecture-sensitive](Performance-Local-Lab#user-content-architecture-sensitive) laptop table (and CI medians on [Performance](Performance#user-content-architecture-sensitive)) is `compare-arch`. **Duplex H2 is TWP-led on published CI @ `062f4e72`:** Win sustain **2,236** vs YARP **25**, Linux **2,741** vs **199** (see [Performance § Architecture-sensitive](Performance#user-content-architecture-sensitive)). Older note @ `1f2d0eee` (Win ≈ **0.63×** / Linux ≈ **0.31×**) is **stale** — deferred DATA / compressed-relay fixes flipped the cell. Do **not** port Kestrel/`StreamCopier` for this row; keep concurrent compressed frame relays. Early-response H2→H1 and WebSocket dual-copy remain TWP strengths.

## Case studies: symptom → tool → root cause → fix

> **Reverted is not forbidden.** A row marked "Reverted", "No cool win" or "CI-proven miss" records what happened *on that code state, on that machine, with that harness* — not a permanent verdict on the technique. Regressions and flat results have many causes that move over time: thermal state, an under-powered A/B, a different bottleneck dominating at the time, a harness artifact, an interaction with another change that has since been fixed or removed, or a buggy first implementation of a sound idea. Before dismissing an idea because a row says it failed, re-read **why** it failed. If the blocking cause has since changed (new hot path, different bottleneck, fixed harness), it is fair game to try again with a fresh baseline. A retry needs a new hypothesis or a materially different implementation, an A/B on the **current** tip, and the same gates as any new change. Treat **laptop-only** reverts (1–2 pairs) as weak evidence; treat **CI-proven** misses as strong evidence for the code state they were measured on, but still not as a ban.


| Symptom                                                                           | Tool that found it                                                                                             | Root cause                                                                                                                                                                                                                                                                                                                                     | Fix                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| --------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| h2c→H1 bridge 8.5k vs peer 46k, high system CPU                                   | `dotnet-dump` + `dumpasync --stats`                                                                            | Response emission convoy on the client write lock; many tiny socket writes                                                                                                                                                                                                                                                                     | Queue all response frames through `Http2FrameWriter` (coalesced writes) — 3.4×                                                                                                                                                                                                                                                                                                                                                                                                                 |
| Same arm flat at ~22k at every concurrency, but faster than peer at c=1           | Concurrency sweep + stage timing (87 µs internal vs 2.6 ms observed)                                           | Frame loop ran each stream's BeforeRequest prefix inline (~44 µs/HEADERS)                                                                                                                                                                                                                                                                      | Start the handler on the thread pool from the ordered dispatch task — 22k → 47k                                                                                                                                                                                                                                                                                                                                                                                                                |
| External-site H2 downloads stalled at exactly 64 KB                               | Standalone repro tool (`tools/H2ExternalRepro`) + a window-size env knob                                       | Flow-control starvation: batched WINDOW_UPDATE threshold larger than the default 65,535 B window                                                                                                                                                                                                                                               | Advertise a reference .NET server stack-class 768 KiB initial stream window in both directions                                                                                                                                                                                                                                                                                                                                                                                                 |
| Two bridge arms at 100% errors after the passthrough change                       | The benchmark suite itself (error-rate SLO)                                                                    | `:scheme` mismatch in compressed header relay on mixed-transport bridges                                                                                                                                                                                                                                                                       | Detect and re-encode the header block with the corrected scheme                                                                                                                                                                                                                                                                                                                                                                                                                                |
| POST arm collapsed 842 → 9 RPS                                                    | Benchmark suite + targeted repro                                                                               | Client DATA frames raced the handler dispatch and were routed before channels existed                                                                                                                                                                                                                                                          | Await the stream's dispatch task before routing its DATA frames                                                                                                                                                                                                                                                                                                                                                                                                                                |
| H1→H2 bridge stuck at ~0.3× peer                                                  | Stage timing (TTFB 240 µs → 1,830 µs as c grows) + `dotnet-trace`                                              | Dual TLS + per-request pipeline; also one dedicated origin H2 connection per H1 client                                                                                                                                                                                                                                                         | Shared `Http2OriginConnectionPool` (0.33× → 0.53× at c=32). Remainder still looks CPU-bound                                                                                                                                                                                                                                                                                                                                                                                                    |
| H3→H2 SLO-failed above c=16 (then 100% errors after pooling)                      | Error log (`TWP_H3_ERROR_LOG`) + RFC 7540 §5.1.1                                                               | Exclusive `ConcurrentBag` cap 16, then concurrent `SendAsync` allocated stream ids off the write lock so a higher id's HEADERS could hit the wire first; the reference .NET server stack implicitly closed the lower idle streams and GOAWAYed                                                                                                 | Shared pool (no exclusive checkout) + allocate stream id and write opening HEADERS under the same write lock. Reverse H3→H2 holds c=64 at 0% errors (`rps-ramp-20260818-130231`)                                                                                                                                                                                                                                                                                                               |
| Inbound H3 ~0.40× peer blamed on “managed QUIC vs MsQuic”                         | Code read of `QuicClientHandler.ListenQuic`                                                                    | Inbound H3 already is `System.Net.Quic` / MsQuic. Pre-match ratios also mixed `quic-http3` vs HttpClient                                                                                                                                                                                                                                       | Matched-client H3→H1 ≈ **0.87**; do not prototype a second QUIC stack                                                                                                                                                                                                                                                                                                                                                                                                                          |
| H1→H2 / H3→H2 still ≪0.80 after pool                                              | Cool A/B + c=1 + `dumpasync`/`dotnet-trace` @ c=32 (`results/h2-origin-choke/`)                                | **Not** dual-TLS polish: c=1 TWP **faster** (1.49×). Residual is **outbound `Http2OriginConnection.SendAsync` queueing** (TTFB≈SendAsync wait grows 624→2263 µs c=8→32; 13 parked `SendAsync` on H3→H2; 102 `SemaphoreSlim` TaskNodes on H1→H2; managed reverse peer only ~7 in-flight forwarders). Monitor slow-path ~2× managed reverse peer | Origin `Http2FrameWriter` exclusive drain: encode+enqueue under short `writeLock`, no `WriteAsync` under the lock (reference .NET server stack model). Cool H1→H2 **0.87× @ c=32** (28,996 / 33,336, `rps-ramp-20260818-170412`/`170452`); H3→H2 **0.64× @ c=32**. TTFB p50 262→894 µs. See `h2-origin-choke/POSTFIX.md`                                                                                                                                                                       |
| H1→H2 / H3→H2 still <0.80 after origin frame writer                               | Cool A/B + grow A/B + gcdump/trace (`results/residual-sub08/`)                                                 | Scaling wait on origin HEADERS (c=1 **1.04×**); **grow 4→32 regresses**; ForceRead/HPACK noise; Channel/Pipe not retained-heap                                                                                                                                                                                                                 | Ranked in `residual-sub08/CONCLUSIONS.md`                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| Monitor.Enter_Slowpath ~9.5% after frame writer                                   | syncblk + speedscope + pool-pick diag; post-fix traces (`POSTFIX.md`)                                          | **~70%** Monitor was `TryPick` + `ConcurrentDictionary.Count` under `entry.Gate`. **c=32:** 0% soft-miss. **c=64:** ~21% soft-miss + CreationGate at max                                                                                                                                                                                       | **Shipped A+B+C:** Interlocked `ActiveStreamCount`; skip CreationGate on Gate-held `Count >= max`; snapshot pick outside Gate. Monitor exclusive **9.5% → 3.1%**. Phase C no further win. Long-window TWP @ c=32 unchanged (~28.7k). Residual still HEADERS fan-in                                                                                                                                                                                                                             |
| H1→H2 still ~0.71× after pool-pick; dumpasync showed ForceRead on origin ReadLoop | Cool re-measure + code path (`POSTFIX-INTAKE.md`)                                                                | Origin ReadLoop still did ForceRead 9+payload and copied HEADERS to MemoryStream; DATA awaited BodyPipe on the loop                                                                                                                                                                                                                            | Shared `Http2FrameIntake` on origin + in-place END_HEADERS decode + sync BodyPipe write. **ForceRead removed.** Best long cool pair this session still **0.71×** (thermally soft absolutes) — next dig is post-headers path, not another receive rewrite                                                                                                                                                                                                                                       |
| Post-intake: is residual WriteResponse / SessionEventArgs / still HEADERS wait?   | dumpasync + topN + gcdump + stage timing (`POSTFIX-POST-HEADERS.md`)                                           | Soft box (IDE CPU); dumpasync: **no** ForceRead, **no** InterimChannel/`SendAsync` park — bridges on client `ReadRequestLine`, origin on `FrameIntake.Fill`. Stage: TTFB ~93% of total, delivery ~5%. Pooling gates not cleared                                                                                                                | **Wait shape fixed.** Do not pool or rewrite H1 write yet. Need cool quiet re-measure + high-RPS alloc/CPU sample before next code change                                                                                                                                                                                                                                                                                                                                                        |
| Quiet re-measure after restart: does cool ratio move? Gate A/B at high RPS?         | Cool pairs + dumpasync + AllocationTick (`quiet-re-measure/QUIET-RE-MEASURE.md`)                                 | High perf: H1→H2 c=32 **0.71×** (31.9k/44.7k); c=64 **0.87×**. High-RPS dump: ForceRead/Interim park still **0**. AllocTick: SessionEventArgs+HeaderCollection **4.5%** (<5% Gate A). Interim channel arrays ~7%+ but gated behind A. Monitor exclusive ~2.5%                                                                                  | **No library change.** c=32 residual confirmed; pooling/write gates still not cleared. Optional: YARP twin AllocTick for asymmetry                                                                                                                                                                                                                                                                                                                                                             |
| YARP twin AllocTick + InterimChannel passthrough lite                             | Twin `gc-verbose` + re-measure (`INTERIM-LITE.md`)                                                               | TWP ~3× AllocTicks/request vs YARP; Interim Channel/segment ~11% TWP-only. Lazy `InterimChannel` when `on1xx` null; H1→H2 passthrough skips relay when no interception                                                                                                                                                                         | Landed. Soft post-lite pair **0.82×** (26.8k/32.5k); cool High-perf confirm blocked by IDE CPU — re-measure on quiet box before publishing ≥0.80                                                                                                                                                                                                                                                                                                                                                |
| Cool confirm after InterimChannel lite                                            | Paired c=32 High perf (`interim-lite-confirm/CONFIRM.md`)                                                      | TWP **33.6k** / YARP **44.0k** = **0.76×** (was **0.71×** pre-lite). Phase-A-class absolutes                                                                                                                                                                                                                                                   | Lite helped (~+5–7% relative) but still ≪0.80. Next: TTFB residual dig on no-intercept path                                                                                                                                                                                                                                                                                                                                                                                                    |
| Post-lite TTFB dig @ ~31k RPS                                                     | dumpasync `--fields` + topN (`interim-lite-confirm/TTFB-DIG.md`)                                               | **20** `SendAsync` on origin **writeLock** (Semaphore maxCount=1, `streamOpened=false`); **6** on `HeadersReceived`; InterimChannel still 0. Lite `on1xx=null` confirmed                                                                                                                                                                       | Residual is **writeLock stream-open convoy**, not headers wait / WriteResponse. Next: shrink work under origin writeLock (HPACK encode+enqueue)                                                                                                                                                                                                                                                                                                                                                |
| H3→H2 cool re-measure + gap fix plan                                                | Cool c=32 pair (`h3h2-fresh/CONFIRM.md`) + `FIX-PLAN.md` / canvas                                              | H3→H2 **0.70×** (26.0k/36.9k) — wiki 0.33× stale. Same origin writeLock; H3 still always allocates InterimChannel                                                                                                                                                                                                                              | **P0** H3 Interim lite → **P1** shrink encode under writeLock → **P2** H3 Via/prep trim → **P3** re-measure other H2 arms                                                                                                                                                                                                                                                                                                                                                                        |
| P0+P1 bundle: H3 lite, Via skip, SoftStream=2, HPACK method cache                 | Cool High perf (`post-p0p1/`)                                                                                  | H1→H2 **0.89×** (37.3k/42.0k); soft confirm **0.82×**. H3→H2 **0.73×** (24.9k/34.2k). Max-conn 16 aborted (soft regress)                                                                                                                                                                                                                       | **H1→H2 c=32 bar closed.** Continue H3→H2 (≥0.80) + re-measure other H2 arms                                                                                                                                                                                                                                                                                                                                                                                                                     |
| Re-measure H2 TLS→h2c / h2c→h2c after intake+lite era                              | Cool High perf c=32 20s (`passthrough-fresh/`)                                                                 | H2 TLS→h2c **0.78×** (51.0k/65.8k); h2c→h2c **0.73×** (49.7k/68.3k) — up from ~0.66/0.70 wiki                                                                                                                                                                                                                                                  | Still ≪0.80 on passthrough; next dig client FrameWriter/HPACK (not origin pool)                                                                                                                                                                                                                                                                                                                                                                                                                |
| HPACK static GetIndex bug + encode under writeLock + scheme patch                 | Cool High perf (`post-hpack-static/` + `post-hpack-confirm/`)                                                  | `StaticTable.GetIndex(name,value)` compared ByteString to string → never matched; EncodeHeaderBlock allocated `new Uri` under writeLock; mixed-transport scheme 0x86↔0x87 patch; SoftStream=1; skip Via on H2 response IsFastPath; skip NoOp HPACK decode on verbatim compressed relay                                                         | **H2 TLS→h2c 0.81×** (45.8k/56.2k) **closed**. H1→H2 **0.85×**. H3→H2 **0.72×**, h2c→h2c **0.74×** still open                                                                                                                                                                                                                                                                                                                                                                                  |
| OriginRelayPool SoftCap 8→1/2 fan-out                                             | Cool re-measure (`post-relay-soft1/2`)                                                                           | Soft=1/2 did not beat Soft≈8 on h2c→h2c (extra cleartext legs)                                                                                                                                                                                                                                                                                 | **Reverted** SoftCap formula; residual is not origin-leg count                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| H3→H2 dump @ 26k RPS + QPACK dict encode                                          | dumpasync (`h3-profile/`) + QPACK O(1) static lookup                                                           | **32/32** `SendAsync` on `HeadersReceived` (not writeLock); **8** origin `ReadLoop`s. SoftStream fan-out already enough                                                                                                                                                                                                                        | Residual is H3 session/QPACK/bridge CPU, not origin write convoy. QPACK static dict + response header path trim shipped; cool ratio still ≪0.80 — next SessionEventArgs-lite / pool                                                                                                                                                                                                                                                                                                            |
| H3 inbound ≪ H2 / ≪ YARP H3→H3                                                    | Cool YARP-first matrix + shape (`h3-vs-h2/`, `h3-verbatim-fair/`)                                              | Full `SessionEventArgs` + response QPACK decode/re-encode on every H3→H3 GET; YARP cool H3→H3 ~26–28k while TWP sat ~20k (0.70×)                                                                                                                                                                                                               | Session-lite for H3→H2/H3/H1 + **verbatim origin→client H3 frame relay** (H2 compressed-relay analogue). Cool H3→H3 **1.14× YARP** (29.6k / 26.0k); H3→H2 / H3→H1 ≥0.80; MITM÷cleartext **0.93**                                                                                                                                                                                                                                                                                               |
| H3 bodiless fast path + PrepareH2 skip + EncodeResponse + compressed DATA→wire    | Cool High perf (`post-encode-response/`)                                                                       | Skip InterceptionContext; drain FIN without body-pump lambdas; skip PrepareH2 RemoveHeader scan on IsFastPath; `QpackEncoder.EncodeResponse` (no List); compressed-relay DATA `ReadExact` into rented wire buffer; ReturnPayload after QPACK decode                                                                                            | Absolutes up (H3→H2 **31.7k**/44.1k; h2c→h2c **65.7k**/91.3k) but ratios still **~0.72×**. Lazy `BoundedBodyPipe` aborted (empty-body race). Skip linked-CTS on fast path aborted (abort cancel lost → ~0.67×). Next: SessionEventArgs-lite / pool                                                                                                                                                                                                                                             |
| H3→H2 SessionEventArgs-lite (`H3H2FastForward`)                                   | Cool High perf (`h3-lite-only/`)                                                                               | Skip entire session/HttpWebClient/Null stream/empty Response on interception-off bodiless H3→H2; keep Request for HPACK only                                                                                                                                                                                                                   | **H3→H2 0.83×** (33.2k/40.0k) **closed**. Lazy BodyPipe re-tried + aborted again (empty-body hang / ~856 RPS). h2c→h2c still **0.74×** (56.7k/76.3k)                                                                                                                                                                                                                                                                                                                                           |
| h2c ThreadPool IOCP floor + SoftCap32 / exclusive drain / sync cont               | Cool High perf (`h2c-iocp-min/`, aborted siblings)                                                             | Profile: LowLevelLifoSemaphore wait ~46%. Mirror worker min onto IOCP; default worker floor ×8/64. SoftCap32 / exclusive FrameWriter / sync continuations / WINDOW_UPDATE enqueue / CTS TryReset all aborted (regress or hang)                                                                                                                 | **h2c→h2c 0.76×** (62.6k/82.5k). Still open vs ≥0.80                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| Compressed finalize sync + CTS TryReset (no SoftCap change)                       | Cool pairs (`h2c-cts-reset2/`, `h2c-soft16/`)                                                                  | Skip PendingFinalizations Task on compressed; TryReset pooled CTS                                                                                                                                                                                                                                                                              | TWP absolutes up to ~65.7k on soft YARP; cool YARP-first still ~**0.75×**. SoftCap floor 16 neutral; SoftCap 32 convoy                                                                                                                                                                                                                                                                                                                                                                         |
| Compressed END_STREAM skip force-flush WINDOW_UPDATE                              | Cool sandwich (`h2c-wu-batch-confirm/`)                                                                        | Tiny-GET forced connection WINDOW_UPDATE pair per ~56 B response (~6% GrantReceiveCredit); batch connection credit to 384 KiB, drop stream credit on close                                                                                                                                                                                     | **h2c→h2c 1.20×** (102.8k/85.9k) **closed — TWP leads**. TWP A/B both ~102k                                                                                                                                                                                                                                                                                                                                                                                                                    |
| Full reverse+MITM cool audit + scheme decode-free + H2→H1 bridge trim             | Cool High perf (`gap-audit/`, `gap-audit-yarp/`, `h2h1-post-cts/`, `h2h1-vs-h2h2/`)                            | Wiki h2c→H2 TLS 0.57× / MITM H3→H2 3.5k stale. Mixed-transport `:scheme` skips Decoder when 0x86↔0x87 patch works. H2→H1: buffer tiny bodies, skip Linked CTS / framing validator / empty Before* on IsFastPath; struct enumerator for LowercaseHeaderNames. New `reverse-http1-mitm` fair twin                                                | **h2c→H2 TLS 1.29×** (89k/69k). H1 plain **1.19×**. H1 TLS **0.91×**. Transparent H1 MITM÷terminate **0.96×**. H2→H2 MITM **104k**. H2→H1 MITM÷cleartext **0.82–0.86×** residual (per-stream H1 fan-out × dual TLS; H2→H2 dual-TLS proves TLS not the choke)                                                                                                                                                                                                                                   |
| Origin HTTPS: unwrap nested HttpServerStream + skip SslStream header flush        | Cool (`ssl-unwrap2/`) + dump diagnosis                                                                         | Direct HTTPS was NetworkStream→HttpServerStream→SslStream→HttpServerStream; header Write flushed every SslStream. Finish() no-op when Content-Length exact                                                                                                                                                                                     | Correctness/cleanup landed; cool MITM÷cleartext still **~0.84×** (47.6k/56.8k). Residual not nesting/flush                                                                                                                                                                                                                                                                                                                                                                                     |
| H2→H1 MITM÷cleartext ≪0.90 after ssl-unwrap                                       | Cool 3/5-rep High-perf (`h2h1-hostcache/`, `h2h1-gate12/`, `h2h1-final/`, `h2h1-harden/`) + thread-time sample | Whole-RT SoftCap serialized warm SslStream reuse; `DataAvailable` closed keep-alives after exact-CL reads; per-request pool-key `StringBuilder`; cert callback `.Wait` on CompletedTask                                                                                                                                                        | **Create-only SoftCap** (`MaxConcurrentHttp11HttpsOriginCreates`, default `Clamp(ProcessorCount,4,32)`); always close on residual `DataAvailable` (no IsFastPath skip); cache `CachedHttp11PoolKey`; sync cert validation. Cool 5-rep median **0.90** / mean **0.92** (`h2h1-final/`); harden 3-rep median **1.03** / mean **0.91** (`h2h1-harden/`). Lock-free pool rent aborted (noisy dips)                                                                                                 |
| H1→H2 still ≪0.80 after pool + named session micro-opts                           | Cool matched A/B (`matched-post-fix`)                                                                          | Dual client+origin TLS + per-request session on an 8-thread box; dumpasync already showed multiple origin `ReadLoop`s (not a single-conn convoy)                                                                                                                                                                                               | **Superseded** by `h2-origin-choke/` (2026-08-18): see row above                                                                                                                                                                                                                                                                                                                                                                                                                               |
| H3→H2 c=8/16 lost ~30–40% vs exclusive-bag after pooling                          | Cool A/B (`profile-baseline`) + `dumpasync`/`dotnet-trace` @ c=16 (`h3h2-c16.dmp` / `.nettrace`)               | Grow threshold 16 pinned all streams on **one** origin `ReadLoopAsync`; **716** `SemaphoreSlim` waiters; H3 GET also did HEADERS + empty DATA                                                                                                                                                                                                  | Grow at **4** active streams + drain FIN then HEADERS+`END_STREAM` for bodiless H3. Recovered **8,418 @ c=16** (`profile-post-fix`, vs phase-0 **8,539**)                                                                                                                                                                                                                                                                                                                                      |
| H2 TLS→h2c / h2c→h2c ~0.63–0.66× cool                                             | `dumpasync` + sampled trace @ c=32                                                                             | `Http2FrameWriter` already on DATA path; `ForceRead` per frame header; HEADERS still two `WriteAsync` under the lock                                                                                                                                                                                                                           | Large-read `Http2FrameIntake` (64 KiB) + enqueue stream-scoped HEADERS on `Http2FrameWriter`. Matched cool h2c→h2c ≈ **0.70**, H2 TLS→h2c ≈ **0.66** (`matched-post-headers-writer`)                                                                                                                                                                                                                                                                                                           |
| Cool H3→H1 ~0.36× peer (12.1k / 33.4k)                                            | Cool pair + trace @ c=32                                                                                       | **Invalid ratio**: TWP `quic-http3` vs peer HttpClient. Trace was session/`HandleAsync`, not MsQuic-native                                                                                                                                                                                                                                     | Match clients; later dual-listen reverse H3 enables **HttpClient both sides** (`matched-httpclient-h3/`, H3→H1 ≈ **0.87**)                                                                                                                                                                                                                                                                                                                                                                     |
| H3→H1 integ empty body; Windows ~0.79× YARP                                       | DualListen / ForcedHttp11Origin + cool pair                                                                    | Fast path buffered only known `Content-Length`; Kestrel `WriteAsync` often **chunked** → body never drained before pool Release; H1 Title-Case names paid QPACK `ToLower` every response                                                                                                                                                       | Drain chunked/connection-close via `LimitedStream` before Release; `NormalizeNamesToLowerAscii` + `HeaderNamesAreHttp2Normalized`; decode H2 HEADERS into Response headers (no second collection). Cool Windows H3→H1 ≈ **0.96×**, H3→H2 ≈ **1.06×**; Linux H3→H1/H2/H3 ≈ **1.04× / 1.15× / 1.20×** ([32552296839](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32552296839), [32552295495](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32552295495)) |
| H1→H3 “name normalize + tiny-body coalesce” looked like H1→H2 gap                 | Cool A/B (`win-parity-audit-20260822-*`)                                                                       | Hypothesis: Title-Case QPACK tax + missing H1→H2-style fast commit / TLS coalesce                                                                                                                                                                                                                                                              | Name-normalize path **fully reverted** (~**1.13× → 0.65×**). Eager-buffer alone also poisoned the pool — see next row.                                                                                                                                                                                                                                                                                                                                                                    |
| H1→H3 Win CI ~0.94×; H1 client + StreamBodyWriter = header-only TLS record        | Cool A/B + dispose/RST dig (`cool-h3-origin-eager64-drain-20260823/`)                                          | Known-CL ≤64 KiB H3 origin bodies streamed via `StreamBodyWriter` → H1 `WriteResponseAsync` then body (same class as lossy H1). First eager-buffer attempt disposed the Quic stream before FIN → **RST / pool poison** (~1.16×→~0.7×)                                                                                                         | Eager-buffer ≤64 KiB **and drain frames to FIN** before `DisposeAsync` in `ForwardOverQuicAsync`. Cool TY/YT ≈ **1.23× / 1.03×**. CI re-measure bridges next. |
| H2→H1 64 KiB ~0.87× YARP (tiny-GET already parity)                                | Cool pair + code compare vs Kestrel/YARP                                                                       | Streamed path stripped Content-Length then empty END_STREAM DATA; pump wrote 8 KiB fills → 8 DATA frames + trailer; `HttpStream` double-buffered socket→8 KiB→dest; QueueDataFrame + 32 KiB flatten                                                                                                                                            | Keep CL + END_STREAM on last DATA; `HttpStream` large-read bypass; in-place DATA framing (flatten **kept**); skip LimitedStream/Via on known-CL fast path; raise flatten budget to **288 KiB**. Cool 64 KiB ≈ **1.13×**; 256 KiB ≈ **0.89×**. Dropping flatten alone still ~0.65×                                                                                                                                                                                                              |
| H2 POST cool ~0.88× / 256 KiB H2→H1 ~0.90×                                        | Shape c=1 vs c=32 + YARP `StreamCopier` (64 KiB) compare                                                       | c=1 TWP **leads** POST (~1.2×); c=32 loses when YARP healthy — multiplex tax (frame-loop copy + shared client writer). Extra body memcpy / coalesce experiments                                                                                                                                                                                | **Kept:** ArrayPool request-body channel + `TryReserve` on `CopyFromAsync`. **Do not:** reserve >1 frame before enqueue; slice control frames into coalesced DATA; drop flatten                                                                                                                                                                                                                                                                                                                |
| H3 early-response Win CI ~0.76× (Linux already ~1.02×)                            | Cool A/B (`fix-early-tls/`) + origin/YARP duplex compare                                                      | `ForwardOverTcpAsync` wrote the full request body before `ReceiveResponse` while the probe origin overlaps after 8 KiB (YARP `StreamCopier` same). H3+MsQuic amplifies the serialization on Windows                                                                                                                                           | Overlap streamed upload with `ReceiveResponse`; fold remaining upload into `StreamBodyWriter` via `Task.WhenAll`. Cool mean ≈ **1.21×** YARP. Do **not** re-land Http3Frame coalesce 256→16 KiB (hurt POST)                                                                                                                                                                                                                                                                                   |
| Duplex H2 was YARP-led @ `1f2d0eee` (~0.63×/0.31×); **superseded** @ `062f4e72` (TWP leads) | CI medians on [Performance](Performance#user-content-architecture-sensitive); older [32688089789](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32688089789) | Concurrent compressed-relay both ways already; deferred DATA / empty-body hardening recovered sustain | **No Kestrel/`StreamCopier` port.** Keep published TWP-led ratios; treat the `1f2d0eee` YARP-led note as historical only. |
| H3→H1 64 KiB GET Win CI ~0.56× / Linux ~0.82×                                      | Cool A/B (`h3-64k-rebaseline/`) + CI re-measure                                                                  | Cool mean ≈ **1.13×** (3118/2688 & 3488/3181); stale CI was pre-`StreamBodyWriter`                                                                                                                        | No library change. Publishable [32611185635](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32611185635) @ `cd276c83`: Win ≈ **1.15×** (3,752 / 3,269), Linux ≈ **1.25×** (5,295 / 4,247). Next body gap: Win H1 TLS 256 KiB ≈ **0.85×**                                                                                                                                                                                                                                      |
| H1 TLS→H1 256 KiB Win CI ~0.85×                                                   | Cool A/B + shape (`h1-256k-cool/`) + YARP StreamCopier compare                                                 | Cool c=1 ≈ **0.83×** (per-request); `CopyBytesToStream` FillBuffer’d **8 KiB** forever — H2 large-read bypass never ran on H1 known-CL copy                                                                                                                                    | Rent **64 KiB** + `ReadAsync` when parser window empty (`HttpStream.CopyBytesToStream`, `106e73b9`). Cool c=1 ≈ **1.16×**, c=32 ≈ **1.09×**. Publishable [32614286032](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32614286032): Win ≈ **1.12×** (2,617 / 2,347).                                                                                                                                                                                                        |
| H1 TLS new-conn Win CI ~0.84x (Linux TWP leads)                                   | Cool A/B + Kestrel SocketConnectionListener / ConnectionDispatcher + bare ceiling                             | Nested SslStream + ClientHello peek + ECDSA + Task.Run + BeginAccept APM + per-accept linger/timeouts + RetryPolicy closures; **lite path forwarded `Connection: close` to origin** → no origin pool under NC                                                                                                                                 | Peek/unwrap/RSA/no-keepalive; abortive SO_LINGER(0) on close; AcceptAsync; CTS pool; session-lite; WaitForData-before-SslStream; 8 KiB rent. AcceptIOQueue **no win**. Bare NC `Connection: close` response-skip fixed. **Strip hop-by-hop Connection before origin write** on H1 terminate lite. Publishable [32625349927](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32625349927) @ `13059143`: Win NC ≈ **1.01×**, Linux NC ≈ **1.01×** YARP (nginx 1st on Linux NC — TWP 2nd). |
| H1→H3 100% err after session-lite (`03159694`)                                    | Bisect `11e32f1c`→`03159694` + curl serve                                                                     | H1 terminate lite gated only on `ForwardHost` + bodiless GET — **H1→H3/H2** with forced upstream H3/H2 took TCP H1 lite against QUIC/h2-only origins                                                                                                                          | Skip session-lite when connection-level `UpstreamHttpProtocol` is Http2/Http3 (`62e5efcd`). Soft coolish H1→H3 ≈ **1.25×**, h2c→H1 ≈ **1.05×**, H3→H1 ≈ **1.09×**. |
| WarmTls H1→H3 + CachedServerAuthOptions gate broke H2 reverse                     | Local lossy H2 + ALPN fail (`No common application protocol`)                                                  | Expanding fixed-cert to any warmed `CachedServerAuthOptions` pinned **http/1.1-only ALPN** while H2 clients offer `h2`                                                                                                                                                        | Gate fixed-cert on `!EnableHttp2` only (H3 clients use QuicListener). H1→H3 host: `EnableHttp2=false` + WarmTls (`8ac422ee`). Cool H1→H3 ≈ **1.16×**; re-measure bridges/bodies/lossy @ tip. |
| H2/H3→H1 64 KiB / lossy H2 still tax many DATA fills                              | Code compare vs H1 ≤64 KiB coalesce                                                                            | H2→H1 / H3→H1 eager-buffer capped at **16 KiB** while lossy/bodies GET is **64 KiB** → stream via ~4× 16 KiB fills (shim delayMs per read)                                                                                                                                   | Raise eager known-CL threshold to **64 KiB** (`Http2ToHttp11BridgeHandler` + `Http3OriginBridge`, `8ac422ee`). CI bodies Win H3→H1 64 KiB ≈ **1.09×** ([32631121563](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32631121563)). |
| H3→H1 tiny Win CI ~0.90×; cool order-noisy ~0.94–1.02×                            | Cool both-order dig + HEADERS+DATA coalesce experiment                                                         | `SendResponseAsync` does separate QuicStream writes for HEADERS then DATA + Flush                                                                                                                                                                                           | **Reverted** (**CI-proven** miss on related coalesce / latency bundle) single-write HEADERS+DATA coalesce (`cool-h3-headers-data-coalesce-20260823/`): cool mean ≈ **0.96×** (no win). |
| H3→H1 c=1 leads ~1.25×; c=32 loses (~0.96×) — multiplex shape                     | Cool c=1 both orders + `dumpasync` @ c=32 (`dig-h3h1-dump2-20260823/`) + SampleProfiler                         | **32/32** parked on origin `ReceiveResponse`→`FillBuffer` (not writeLock/SoftCap). CPU: both TWP and YARP ~60% `LowLevelLifoSemaphore` wait — not a unique ThreadPool starve. QPACK/Normalize ≪1% exclusive                                                                 | Next: cycle-time after status line (body buffer → QPACK → Quic write → pool Release) vs YARP `HttpForwarder`; optional AllocTick asymmetry. Soft re-measure @ `8e5c181b` (`cool-h3h1-shape-20260823/`): c=1 ≈ **1.60×**, c=32 ≈ **1.07×** — CI Win still ~0.89× @ prior tip; re-measure bridges in flight. |
| H3→H1 early origin Release / skip client Flush before CompleteWrites              | Cool A/B (`cool-h3h1-early-release-20260823/`, `cool-h3h1-skip-flush-20260823/`)                               | Hypothesis: free H1 socket sooner / avoid MsQuic Flush tax on fast path                                                                                                                                                                                                     | **No cool win** (~0.95–0.98×). Reverted (**laptop-only** evidence). |
| H1→H3 / h2c→H3 Win CI closed @ `8789d6de`                                         | CI bridges [32636039240](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32636039240)           | Eager ≤64 KiB H3 origin body + FIN drain before Dispose                                                                                                                                                                                                                     | Win H1→H3 ≈ **1.04×**, h2c→H3 ≈ **1.05×**. Still open: Win h2c→H1 ≈ **0.96×**, H3→H1 ≈ **0.89×**; lossy H2 16 vs 17. |
| H3→H1 ForwardHost Host rewrite (match YARP HttpForwarder)                         | Cool A/B (`cool-h3h1-host-rewrite-20260823/`)                                                                  | Hypothesis: :authority `localhost:<listen>` on H1 Host wire vs origin `127.0.0.1:<port>`                                                                                                                                                                                    | **No cool win** (~0.94–0.99×). Reverted (**laptop-only**). |
| h2c→H1 early origin Release before EmitSynthetic                                  | Cool lead ~1.03×; CI re-measure [32638840153](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32638840153) @ `253e8716` | Hypothesis: free H1 socket before H2 frame emit                                                                                                                                                                                                                             | **CI-proven miss**: Win h2c→H1 still ~**0.95×**; **Lin h2c→H1 regressed** ~1.03×→**0.96×**. Reverted. |
| h2c→H1 ForwardHost Host rewrite                                                   | Cool A/B (`cool-h2ch1-fwdhost2-20260823/`)                                                                     | Same Host rewrite on H2→H1 bridge                                                                                                                                                                                                                                           | **No clear cool win** (YT ~0.97×). Reverted (**laptop-only**). |
| Lossy H1 Win re-measure @ `253e8716` ≈ **1.00×** (662/662)                          | CI lossy [32638842839](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32638842839)            | Prior ~0.99× noise                                                                                                                                                                                                                                                          | Closed **≥1.00×** (nginx 1st 634 — TWP 2nd). Win lossy H2 still 16 vs 17. |
| Lossy H2 HOL: NullOriginStream lacked SETTINGS_MAX_CONCURRENT_STREAMS             | Cool + CI lossy [32643126466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32643126466); bridges tax @ same tip | Hardcoding MaxStreams=8 on NullOriginStream closed lossy (Win **3.47×**) but tax'd Win tiny-GET h2c→H1 / H2→H1 (~0.90×) via extra TCP handshakes at c=64. | **Landed** lossy-only: probe sets `ResourceLimits.MaxConcurrentStreamsPerConnection=8` when `IsLossy` (`WithMaxConcurrentStreams…`); Http2Helper appends SETTINGS. Tiny-GET keeps default 256. Cool lossy **29/15**; cool h2c ≈ **1.04×**. Re-measure lossy+bridges. Dispose harden on `TcpClientConnection` kept. |
| Lossy H1 Win cool ~0.86× (p50 +16 ms vs YARP)                                     | Cool A/B + userspace delay shim analysis                                                                      | Fast-path `WriteResponse` then `CopyBody` emitted a **header-only TLS record** before body; shim pays `delayMs` per read → ~3 extra 5 ms trips                                                                                                                                                                                                  | Materialize known-CL ≤64 KiB on fast path + coalesce headers+body (`bc768069`). Cool ≈ **1.00×**; CI [32620889168](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32620889168): Win **663/664**, Linux **1199/1196**.                                                                                                                                                                                                                                                                            |
| GHA `compare-post`/`compare-arch` failed; laptop H3 POST/slow passed              | Failed run logs ([32602145518](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32602145518), [32602146550](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32602146550)) | (1) Dual-listen: TCP ephemeral then QUIC UDP same port → Windows `WSAEADDRINUSE` when UDP busy/excluded. (2) Incomplete `StreamBodyWriter` + `DataAvailable==0` pooled origin sockets with unread CL → next request `H3_INTERNAL_ERROR` (HeadersRead slow-consumer + warmup cancel amplifies on 4 vCPU) | Retry ephemeral TCP+QUIC bind in `ProxyServer.Start`/`AddEndPoint`; always close origin on incomplete StreamBodyWriter; YARP/nginx dual-stack free-port pick |
| H3→H1 latency bundle (skip drain / skip Flush / HEADERS+DATA coalesce)            | Cool absolute win (`cool-h3h1-latency-bundle-20260823/`) + CI bridges [32652931261](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32652931261) @ `3f948409` | Cool c=64 TWP ~25k (tip ~20–23k); laptop YARP ~30k → cool TY ~0.85×. Trace @ c=64: p50 gap not exclusive CPU. | **CI-proven miss**: Win H3→H1 **0.92× → ~0.87×** (13,391 / 15,444). Lin H3→H1 still leads (~1.11×). Lossy Lin H3 improved ~0.76×→~**0.89×** (278/314) but still <1.00×. **Reverted** (`2bf18d75`). |
| H2→H1 Memory ~5–9× YARP at RPS parity                                              | Saturation RSS sampler + bag lifetime analysis                                                                 | `ConcurrentBag<Task>` PendingSynthetics/Finalizations retained completed Tasks (session closures) for client H2 conn life; full SessionEventArgs per stream on IsFastPath                                                                                                  | **`Http2PendingWork`** remove-on-complete; H2→H1 warm `TryRentPooled` + `HeaderBuilder` wire (H3→H1 analogue). Re-measure Block B Memory. Do not shrink windows / single-conn. |
| H3→H1 Win ~0.993× residual after one-pass QPACK                                   | Cool A/B + gen0 on post-status path                                                                            | Per-response `MemoryStream` QPACK builder + Latin-1 string round-trip + `new byte[]` tiny body                                                                                                                                                                               | ThreadStatic **`ResponseBlockBuilder` rent**; span `AddHeader`; BufferPool body when `Available` covers CL. Bridges CI @ `0ff3673c` / [32685354747](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32685354747): Win **1.12×** (27,046 / 24,085); Linux **1.09×**. |
| H3→H3 Win CI ~0.85× YARP; MITM Full÷Reverse ≪0.80 on H2/H3/H1 arms ([32960766249](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32960766249)) | Cool paired A/B (`h3h3-dig/`) + `compare-product` MITM arms | H3→H3: per-frame QUIC I/O. MITM Full: probe-only fast path coupled product code to RPS harness header name; H2 `!wouldInjectVia` bail; H3 Via gate blocked preencoded relay with default pseudonym | **Landed v1** @ `df172718`: `MitmCompressedRelayHelper` append-only (max 4 unique headers); H2 zero-copy append suffix; all MITM arms ≥ **0.70×** on GHA median ([33041445371](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33041445371) ×3). **Landed v2** @ `acfb27e1` ([#981](https://github.com/justcoding121/titanium-web-proxy/pull/981)): `MitmStaticRebuildHelper` drop-only static rebuild (max 4 unique drops) + non-unique trailing append (second `Set-Cookie`); modify value / body still full re-encode. Three MITM tiers: **Lite** (unchanged relay), **Append/Strip-lite** (append or drop-only on static GET), **Full session** (modify/body/multi-edit). v2 GHA medians @ `acfb27e1` — Win [33087085235](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087085235)/[88466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466)/[91622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622), Lin [88466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466)/[91622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622)/[33105885748](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33105885748); all MITM arms ≥ **0.70×**; one Lin arm (H1 TLS→H2 plain Full÷Reverse) −6% vs v1 (0.931 vs 0.991), within harness noise. |
| H3→H1 sticky ConcurrentBag TCP pool (bypass factory poolLock)                     | Cool tip-vs-sticky both orders @ c=32 (`cool-sticky-vs-tip-20260823/`)                                         | Hypothesis: CI 4 vCPU multiplex tax on poolLock/queue                                                                                                                                                                                                                      | **Cool flat** (~1.07× both). Reverted (**laptop-only**; under-powered 1–2 pairs). |
| H3→H1 Request/Response ConcurrentBag + QPACK ArrayPool EncodeResponse             | Cool same-thermal tip-vs-pool @ c=32 (`cool-pool-qpack-20260823/`)                                             | Hypothesis: HeaderCollection graph + QPACK `byte[]` gen0 under 32 wakeups                                                                                                                                                                                                  | **Cool flat** (tip ~1.08×, pool ~1.06×). TWP absolute sometimes +high single digits; ratio not ≥+2%. Reverted (**laptop-only**). |
| H3→H1 FIN-drain overlap with origin TCP + message pool                            | Cool both orders (`cool-pool-overlap-20260823/`)                                                               | Hypothesis: hide Quic FIN read behind origin FillBuffer (do not skip drain)                                                                                                                                                                                                | **Cool miss** (order-noisy mean ≪ tip). Reverted (**laptop-only**). |
| H3→H1 one-pass H1 headers → QPACK (no Response/HeaderCollection)                  | Cool tip-vs-onepass YT @ c=32 (`cool-onepass-v2-20260823/`) + H3 integ                                        | Post-status HeaderCollection graph + EncodeResponse under 32 wakeups (CI 4 vCPU gen0)                                                                                                                                                                                      | **Cool YT win**: one-pass TWP÷YARP ≈ **1.24×** (20,893/16,904) vs tip ≈ **1.18×** (19,807/16,843); TWP absolute +~5%. TY polluted by soft YARP. Unit+H3 integ green. |


### RPS improvement pass (2026-10-01)

Phase 0–2 on tip after `062f4e72` (H2 correctness ~+1.5k LOC). Mac not profiled.

| Item | Outcome |
|---|---|
| Re-measure HEAD (`b0fd4e62`) vs `062f4e72` | Local cool pairs + GHA Win [36844013455](https://github.com/justcoding121/titanium-web-proxy/actions/runs/36844013455) / Linux [36844018807](https://github.com/justcoding121/titanium-web-proxy/actions/runs/36844018807). GHA H1 reverse Win **25.1k** / Lin **35.4k**; H2 reverse Win **85.1k** / Lin **61.1k** — no hard cliff vs published tables. |
| Lazy non-unique `HeaderCollection` maps | **Kept** (null-tolerant enumerator/COW). |
| H3 session CTS pool + static cold-open factory | **Kept** (connection-token link retained). |
| H1 terminate-lite shell reuse | **Kept** as await-safe `ConcurrentBag` (ThreadStatic raced across awaits → `HTTP/0.0 0`). DataAvailable close guard unchanged. |
| H2 origin eager-buffer 8→64 KiB | **Kept** (match H3→H1); RSS trade-off noted for Linux CI A/B. |
| `RequestHeaderSet` COW / MutationCount | **Kept** (lite/recycle path survives pure set/append). |
| Skip `HttpInterceptionContext` when no predicate; pooled header-fragment buffer | Predicate skip already in place. **Fragment pool tried → reverted** in review: captured `CapturedCompressedHeaders` is shared with the async relay and stream-state recycle, so return-on-clear double-returned the array (shared-buffer corruption risk). Needs explicit single-owner semantics before a retry. Do **not** pool `SessionEventArgs`. |
| Env knobs (Win H1 TLS tiny GET) | `twp-ab/env-knobs2`: default ~22k; `DOTNET_gcConcurrent=0` **13.7k** (hurt); `TWP_RPS_THREADPOOL_MIN=32` ~24k / `128` **15.4k** (hurt); `DOTNET_GCHighMemPercent=90` ~21k. No public gen0-size env on .NET 10. `SOCKETS_INLINE_COMPLETIONS` Linux-only — Docker engine unavailable on the Windows laptop this pass; leave for a Linux GHA / Mac-deferred follow-up (no code change). |
| Product-default timeouts (30s) | `timeouts30` ~**30.0k** RPS vs default ~22k on same laptop session — **no >3% tax**; **no DeadlineRegistry change**. |
| Duplex H2 wiki note | Corrected: published CI @ `062f4e72` is **TWP-led** (older `1f2d0eee` YARP-led note is stale). |

### Linux H2/H3/WS gap close — baseline (2026-10-02)

Pinned at `c6b39165`. Product code matches the published Windows/Linux tables @ `41f4adee` (commits after that SHA are wiki, docs, and the macOS ramp timeout only). In-flight `rps-saturation` runs on `c6b39165` / `be4d4e89` are the same product. Do not mix those CSVs with runs taken after the harness or flow-control changes below.

WS H2 harness fix (CI-proven, `f2061c27`): Linux median **42,050** vs the old **1,532** (HAProxy **38,112** vs **1,537**). Windows **28,294** vs **23,836**. The client had Nagle on and wrote the HTTP/2 frame as two TLS records, so both peers waited out the Linux delayed ACK. Runs [37004979850](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004979850) / [37004984433](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004984433) / [37004988043](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004988043). macOS median is noisy (6.1k / 7.7k / 19.4k).

**H2 credit-sized DATA frames — kept** (`5e3da4db`, CI-proven ratios, not a cool paired absolute). The Linux shard that owns `twp-reverse-http2-cleartext-body256k` ([37005004373](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005004373)) ran at about half the published absolute for every peer, so that absolute is not a re-measure of `41f4adee` and is not pasted into the heavier table. Same-run c=64 SLO medians: Titanium **1,597** / HAProxy **1,804** / YARP **1,353** (0 errors). Ratio vs HAProxy **0.89×** (published **0.80×**, 2,976 / 3,705). Ratio vs YARP **1.18×** (published **0.96×**). The untouched 64 KiB control on that same shard holds the published Titanium÷YARP ratio (**1.15×** both; absolute 5,896 vs YARP 5,121). The other streamed writer arm, H2 TLS→h2c 256 KiB, landed on the normal-speed shard ([37005000462](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005000462)): **1,790** vs published **1,766** (+1.4%, inside noise) and Titanium÷YARP **1.32×** vs **1.36×**. Windows shard 2 ([37005012067](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005012067)) shows a lower ratio on both the 256 KiB arm (1.41× → 1.29×) and the untouched 64 KiB arm (1.27× → 1.19×), so it does not isolate this change. There is no 1 MiB harness arm; the 1 MiB integration test completes. Heavier-body tables stay @ `41f4adee` because shard 1 and shard 2 were different runner speeds and must not be pasted as one table. macOS bodies were not re-measured.

**H1 POST @ `1632b059`.** 64 KiB request + 64 KiB response: Windows TWP÷YARP about **1.44×**, Linux about **1.51×**.

**H3 per-stream scratch — kept** (`f2061c27`). Cleartext H3→H1 (Block C) moved Titanium÷YARP from **0.93×** to **1.02×** on Windows (15,068 vs YARP 14,729) and from **1.09×** to **1.13×** on Linux (20,833 vs YARP 18,511). Linux HAProxy on that run is still ahead (**22,785**). RSS did not grow (Windows 104 MiB vs 102 MiB; Linux 142 MiB vs 144 MiB). The TLS-origin product filter ([37005024499](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005024499) Linux, [37005028454](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005028454) Windows) failed `validate-compare-product-gates.ps1` only because `arm_contains` dropped the MITM twins ("partial pair"). Reverse ratios on those CSVs are Linux **1.05×** (24,889 / 23,674) and Windows **0.94×** (13,315 / 14,170), both above the 0.60 floor. Linux vs HAProxy on that arm is **0.91×** (24,889 / 27,276), the same as the published 19,461 / 21,322. Windows absolute 13,315 vs published 13,870 is inside the ~5% noise band (samples 13,315 / 13,858 / 13,131). `compare-spot` Win+Linux ([37004996572](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004996572) / [37004992722](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004992722)) did not show a tiny-GET drop on the H2 arms this change does not touch. QPACK block buffer, VarInt batching, skip-Flush, and tiny HEADERS+DATA coalesce stay off: the scratch gain is real and small, HAProxy is still ahead, and there is no new profile that says the next cut is one of those.


## Linux C# limit ledger

Every Linux row that trails a native peer in the published tables, classified as **Noise** (inside the same-job A/A band), **C# floor** (TWP is at the bare managed/OpenSSL ceiling or ahead of the managed peer; the remaining gap is native-C peer code and cannot be closed without leaving managed code or runtime knobs) or **Real room** (a TWP-owned frame above the 1.5% gate). Evidence strength: **VM-only** means a 4 vCPU shared box (load generator, origin and proxy compete for CPU), diagnosis-only, no run ID; **CI-proven** means a GitHub-hosted `rps-ab.yml` / `rps-profile.yml` run, linked in the row.

How the classification was made: `rps-profile.yml` / `profile-arm.sh` (perf `-g`, `dotnet-trace`, gc-verbose ticks) split the proxy tree into TWP managed / .NET libs / SslStream + OpenSSL / kernel / GC / JIT / thread pool / locks; a TWP-owned frame needs more than 1.5% inclusive CPU on the call graph and a self-time share, to be a Phase-2 candidate. `rps-ab.yml` pairs baseline and candidate on one VM (alternating, at least 5 pairs) and applies a CI-based keep gate. An A/A run of 5 pairs on the authoring VM gave RPS -2.7% [-5.7, +0.3] and CPU/request within 4%, so a 2% claim needs 6+ pairs or longer runs there.

| Row (published Linux) | Class | Evidence | Code state | Strength |
|---|---|---|---|---|
| H1 plain tiny GET vs nginx / HAProxy | C# floor (about 10% above bare managed, about 60% above native) | TWP 25.7 us/req vs bare managed 23.2 vs nginx 14.7 / HAProxy 16.7. Kernel 56% of TWP samples; TWP managed 14% but every TWP-owned inclusive frame below the gate after the shell-pool change (AddHeader 0.85%, ResetWireState 0.88%, origin pool Release + TryRentFromPool about 0.9% together) | Kept: lock-free terminate-lite shell pool (`6d150be7`). CI, 10 pairs × 20 s ([37042167070](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37042167070)): CPU/req **-2.64% [-3.71, -1.56]**, RPS +4.08% [-3.25, +11.40] (noise), RSS and p99 noise. The VM's +5.6% RPS / -8% CPU/req did not reproduce at that size on the runner | CI-proven (CPU/req) |
| H1 plain->TLS, TLS->plain, TLS->TLS tiny GET vs nginx / HAProxy | C# floor | After the shell-pool change TWP 30.9 us/req vs bare managed TLS 30.5 (57.7k vs 59.0k RPS); nginx 19.7 / HAProxy 20.2. Same TLS 1.3 / AES_256_GCM_SHA384 / RSA-2048 on every arm (tls-parity sidecar) | Same commit. CI ([37042167070](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37042167070)): RPS +0.32% [-1.71, +2.36], CPU/req -1.51% [-3.81, +0.80], both noise; RSS **-2.98% [-5.72, -0.24]**; p99 noise. No regression, no CI-proven speed-up on TLS | CI-proven (no change) |
| Keep-alive TLS tiny GET, TLS cost row | C# floor (same path as above) | Same arm family as H1 TLS tiny; not separately profiled | None | Inferred, not measured |
| WebSocket H1 TLS->TLS vs Envoy / nginx / HAProxy | C# floor | TWP 59.5k vs YARP 53.4k RPS on the same VM; TWP-owned managed share 2.6% (0.7 us of 27.7 us/req), kernel 54%, SslStream + OpenSSL 18%. The relay is one `ReadAsync` and one `WriteAsync` per frame (`StreamExtensions.CopyToAsync`) with `NoDelay` on both sockets, so there is nothing to coalesce; the only TWP allocation is the `ReadAsyncSlow` state-machine box (about 350 B/frame, GC about 0.1% of CPU) | None | VM-only |
| H3->H1 plain / TLS vs HAProxy | C# floor against a native QUIC peer | CI profile, c=64 ([37040561923](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37040561923)): cleartext TWP 18.6k RPS at 105.6 us/req vs YARP 17.6k at 116.3 us/req. Kernel (QUIC UDP + origin TCP) is 46 us/req, .NET libs (System.Net.Quic) 17, TWP managed 11.4, Monitor 3.4, thread pool 2.3, GC 2.2. No TWP self frame above 0.9%; the 20-40% inclusive frames are async chains that contain the I/O. The only TWP frame just above the gate is `Http3FrameScratch.Rent` at 1.6% inclusive (0.4% self), worth at most about 1.5%, below the +2% keep threshold. The TLS-origin arm (`mitm-http3-to-http1`, 125 us/req) adds 10 us/req of SslStream + OpenSSL and has the same shape. Distro HAProxy has no QUIC, so the native peer was not profiled | Tried, not kept (see the bundle note under the hypothesis table) | CI-proven for TWP vs YARP; HAProxy side not profiled |
| 256 KiB H2 TLS->H1 vs HAProxy / Envoy / YARP | C# floor; kernel- and copy-bound | TWP 2.70k vs YARP 2.47k RPS and 487 vs 667 us/req; kernel 44%, OpenSSL 12%, TWP managed 4.8% with no self frame above 0.6%. HAProxy on the authoring VM produced 1.73k RPS with 13 errors, so it is not a usable peer locally. Cloud VM (2026-10-03, 4 vCPU, c=64, `cpu-clock`, one 20 s window, diagnosis only): TWP **2,564** / YARP **2,266** / HAProxy **3,373**. Kernel 43% of TWP samples, OpenSSL 7%, TWP self 6.4%. Largest TWP self frame is `Http2BodyStreamWriter.CopyFromAsync` at **1.27%**, under the 1.5% gate. Envoy was not installed | None | VM-only |
| 256 KiB H1 TLS GET vs HAProxy | C# floor | Cloud VM, same capture: TWP **4,555** / bare managed **4,102** / HAProxy **4,464** / YARP **3,478** / nginx **2,460**. Kernel 47%, OpenSSL 14%, TWP self 4.4% with no Titanium frame at or above 0.30% self. TWP is ahead of the managed peers | None | VM-only |
| 256 KiB H3->H2 TLS vs YARP | C# floor | Cloud VM, same capture: TWP **1,034** / YARP **1,238** (about 0.84× on this single window; published Linux is 832 / 906). Kernel 21%, MsQuic + `System.Net.Quic` 15%, coreclr 13%, TWP self **1.6%**. Largest TWP self frame is `Http3Frame.WriteLargeAsync` at **0.47%**; its 17% inclusive time is the QUIC write it awaits. Allocation ticks are 74% `Pipe` `BufferSegment`. No native H2/H3 peer on this VM | None | VM-only |
| POST 64 KiB H1 TLS->H1 vs HAProxy | C# floor against native | Cloud VM, same capture: TWP **7,678** / bare **7,146** / YARP **5,752** / nginx **6,181** / HAProxy **11,475**. Kernel 51% of TWP samples. Largest TWP self frame is `HttpStream.CopyBytesToStream` at **0.43%**. TWP leads the managed peers; the remaining gap is HAProxy | None | VM-only |
| New-connection H1 TLS | Noise / handshake-bound | Cloud VM, `--no-keepalive`, same capture: TWP **1,337** at 1.2% CPU / bare **1,530** / nginx **1,422** / HAProxy **1,315** / YARP **1,256**. Of the samples taken, OpenSSL is 46% and TWP self is 1.1%. Throughput is the handshake, not a proxy frame | None | VM-only |
| 64 KiB H1 TLS GET, 256 KiB H2 plain->H1 | Not profiled; expected C# floor | Same relay and TLS path as the 256 KiB H1 TLS and H2 TLS->H1 rows above. No separate capture | None | Not measured |
| Lossy rows, early response, slow consumer | Noise / latency-bound (not profiled) | Published gaps are 1-4% or the throughput is set by the injected delay / loss; classification is from the row shape, no profile was taken | None | Not measured |
| Duplex WS (arch) vs 37.6k | C# floor | Same WS relay as the profiled row | None | Inferred |

Phase-2 hypotheses. Rows marked not done stayed below the 1.5% frame gate. The last two were measured as one bundle at a 1% keep bar and were not kept:

| Hypothesis | Result |
|---|---|
| Lite-path string caches (origin Host, Connection / Content-Length / Content-Encoding span checks) | Not done: `Request.ApplyTransparentForwardCleartextHost` / `HttpHostHeader.Format` and the header checks are below 1% inclusive on H1 plain and TLS |
| HeaderParser per-connection interning | Not done: unknown-header `HttpHeader` allocation is about 360 B/req but GC is 0.3-2% of CPU, below the gate |
| Body copy into the HeaderBuilder buffer tail | Not done: no body-copy frame above the gate on tiny GET; large-body rows are kernel- and OpenSSL-bound |
| Lock-free origin pool rent | Not done: `TcpConnectionFactory.Release` + `TryRentFromPool` are about 0.9% of samples; a prior lock-free attempt was already aborted for noisy dips, and the fresh profile gives no reason to retry |
| `ForwardH1TerminateLiteAsync` as `ValueTask<bool>` | Tried, not kept: the box is a large share of allocations, but the paired A/B below showed no CPU or RPS gain and higher RSS |
| Thread-pool idle spin (`ThreadNative_SpinWait`, 3-5% of CPU) | Not done: it only responds to runtime configuration knobs, which are excluded |
| QPACK decode-list presize, lock-free HTTP/3 frame-scratch pool, 2-byte HTTP/3 frame-header read | Tried, not kept: stacked paired A/B below. No TWP-owned frame was large enough once the sample was doubled |

A 1% bundle (QPACK list capacity, `ConcurrentQueue` frame scratch, one 2-byte HTTP/3 frame-header read, and a pooled `ForwardH1TerminateLiteAsync` state machine) was measured on Linux and not kept. Baseline `1632b059`, harness identical on both sides.

The H1 pooling commit (`a4f31164`) was dropped on its own. 10 pairs × 20 s ([37090856643](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37090856643)): plain RPS +2.62% [-1.10, +6.33] and CPU/req -0.63% [-2.07, +0.81], both noise, RSS **+1.13% [+0.02, +2.25]**; TLS RPS +0.30% [-1.39, +1.98] and CPU/req +0.09% [-1.65, +1.83], both noise, RSS **+2.14% [+0.35, +3.94]**. No throughput gain, and RSS was up on both arms.

The three HTTP/3 commits were then re-measured at 20 pairs ([37092196808](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37092196808), candidate `ab4a5226`). Cleartext RPS +1.19% [-1.49, +3.86], CPU/req +0.03% [-1.26, +1.31]. H3→H1 RPS -0.35% [-2.15, +1.45], CPU/req +0.59% [-0.94, +2.13]. An earlier 10-pair look ([37090858928](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37090858928)) had wider intervals and higher means (cleartext RPS +3.89%, H3→H1 RPS +1.34%); those means moved to zero once the sample was doubled. No arm was CI-negative, and none cleared +1% with a CI excluding 0. The branch was not merged.

**Linux conclusion.** There are no CI-proven 1%+ micro-wins left at the current architecture. The kept changes (WS H2 harness fix, H2 credit-sized frames, H3 per-stream scratch, lock-free H1 shell pool) were each CI-gated, and the four candidates above were not kept. This is a statement about the profiled Linux tiny-GET arms and the stated constraints (no unsafe or struct tricks, no runtime knobs, no shrunk H2 windows, no skipped FIN drain). It is not a proof that no gain exists: at 10-20 pairs the RPS intervals are about ±2-4% and CPU/request about ±1.3-2%, so a gain under about 1% cannot be detected. The heavier rows profiled on a 4 vCPU cloud VM on 2026-10-03 (256 KiB H1 TLS, 256 KiB H2 TLS to H1, 256 KiB H3 to H2 TLS, POST 64 KiB, new-connection H1 TLS) are the same floor: no Titanium self frame cleared 1.5%, so nothing was changed. Those captures use `cpu-clock` because the VM has no hardware performance counters, and they turn on the profiling runtime flags, so the RPS figures are diagnosis only and are not a re-measure of the published tables. macOS rows where YARP (also managed) leads, such as H1 plain to H3 and H1 TLS to H2 plain, are unprofiled and are not covered by this conclusion. Larger changes (a buffered frame reader with pushback over the whole H3 request stream, a custom TLS path, io_uring-style I/O) are architecture-level and are not planned.

The shell-pool profile finding is recorded here because it supersedes the `ConcurrentBag` note in the 2026-10-01 table: `ConcurrentBag.Count` freezes every per-thread list under a `Monitor`, and Rent and Release run on different thread-pool workers, so the bag was a contention point (Release 7.1% inclusive, Rent 2.0% before the change). The replacement keeps the same single-owner semantics (a shell is dequeued by `Rent` and enqueued only by `Release`), is covered by `H1TerminateLiteClientPoolTests`, and the pool cap (256) is unchanged in effect. A first CI run with 8 s windows ([37039755308](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37039755308), 6 pairs) was too noisy to decide (RPS CI about ±15%). The 20 s × 10-pair re-measure above is what the keep decision rests on: plain passes the gate on CPU/request, TLS is flat, and nothing regressed.

## Cross-OS YARP parity profiles (2026-12-04)

Phase 0 captures for the cross-OS parity work, taken on the three lab hosts (this Windows 11 laptop, `linuxmini`, `macmini`) with the probe built from `develop` @ `ebf3f0bfa`. **These are diagnosis captures, not published rows**: they use short windows, and the macOS host was not idle for part of the session (see the macOS section). Re-measure on an idle host before quoting any ratio.

### Family C — 256 KiB `H3 → H2 TLS` is a pipe-churn problem, not a transport limit

The row that trails YARP on all three OSes. Shape first, from the ramp (warmup 2 s, measure 8 s):

| Host | TWP at c=8/16/32/64 | YARP at c=8/16/32/64 |
| :--- | :--- | :--- |
| Windows laptop | **1356 / – / 989 / 989** (peaks at c=8, then *falls*) | 1941 / – / 1773 / 1572 (flat) |
| linuxmini (12 vCPU) | 1542 / 1842 / 1847 / 1914 | 1801 / 2104 / 2112 / 2218 |

Titanium peaking at the lowest concurrency and declining after it is the "serialization point" shape from [Technique 1](#user-content-technique-1-concurrency-sweep-as-a-shape-test), not a per-request cost problem.

The allocation profile says where it serializes. GC allocation ticks over the c=32 measure window, same shard (`h3-h2tls-body256k`), `RpsAllocTicks --top 30`:

| Host | Total | `System.IO.Pipelines.BufferSegment` | `Http3Frame+<WriteLargeAsync>` box |
| :--- | ---: | ---: | ---: |
| Windows laptop | 686 MB / 6,441 ticks | **323 MB (47.1%)** | **119 MB (17.4%)** |
| linuxmini | 1,748 MB / 16,409 ticks | **1,166 MB (66.7%)** | **165 MB (9.4%)** |

Two thirds of all allocation is pipe segments, and the second line is an async state machine box allocated per DATA frame. That is `BoundedBodyPipe.CopyToAsync` (`src/Titanium.Web.Proxy/Network/Streams/BoundedBodyPipe.cs`): it awaits `PipeReader.ReadAsync`, then loops `foreach (var segment in buffer) await destination.WriteAsync(segment, …)`. Every segment boundary is one `QuicStream.WriteAsync` and every await is one `WriteLargeAsync` box, so a 256 KiB body costs dozens of pipe segment allocations plus dozens of async boxes and QUIC writes.

`WriteLargeAsync` also issues the 16-byte VarInt header as a **separate** `stream.WriteAsync` before the payload. A single coalesced header+payload write for that path was tried on Windows in 2026-10-09 and not kept because it *hurt* the slow-consumer arm (see the note above), so the fix here cannot be "copy into one buffer" alone: the segment boundary has to disappear, not be copied across.

**Direction for Phase 2:** drain the pipe with `ReadOnlySequence` awareness so one `WriteAsync` covers the whole contiguous run instead of one per segment, and keep the header write out of the per-segment path. Gate on allocation ticks per request dropping and RSS not regressing.

### Family D — `Early response H2 TLS → H1` (Windows)

> **Fixed — see [the per-chunk framing follow-up](#follow-up-the-per-chunk-framing-was-the-cost-and-coalescing-it-closes-the-gap).** The row below is the October baseline. The `0.76×` was HTTP/1.1 chunked request framing in `BodyStreamWriter` (three unbuffered writes plus a `ToString("x")` per chunk), not the response path; on a 4-vCPU cap it now runs 0.98–1.08× of YARP. The RSS growth recorded here is separate and still open.

`compare-arch` / `h2tls-h1c-early64k`, c=8→64, warmup 2 s, measure 8 s, this laptop:

| Arm | c=8 | c=16 | c=32 | c=64 | Peak RSS |
| :--- | ---: | ---: | ---: | ---: | ---: |
| Titanium | 7,762 | 7,914 | 7,275 | **8,381** | **320.8 MB** |
| YARP | 8,461 | 9,689 | 10,270 | **11,090** | 162.6 MB |

0.76× on RPS and **1.97× on RSS**. YARP scales monotonically with concurrency here while Titanium plateaus near 8k, and Titanium's RSS climbs at every step (127 → 174 → 214 → 321 MB) where YARP's stays under 163 MB. Both parts matter: the RSS growth across the ramp is the signature of holding per-stream response state, so this belongs with the Family D window-update work rather than with the early-response handler alone.

Re-run after the body-pipe change (`89ab1324f`), same shape and the same conclusion:

| Arm | c=8 | c=16 | c=32 | c=64 | RSS at c=8 → c=64 |
| :--- | ---: | ---: | ---: | ---: | :--- |
| Titanium | 6,317 | **9,020** | — | 7,907 | **231 → 277 MB** |
| YARP | 8,433 | 11,351 | 10,739 | **11,943** | 118 → 156 MB (flat) |

The workload is a 64 KiB POST whose origin starts responding after 8 KiB, so the response arrives while the client is still uploading — request body and response body are in flight at the same time.

**The shape is the finding, and it is not a per-request cost problem.** Titanium peaks at c=16 and then *declines* as concurrency rises, while YARP is monotonic; and Titanium's RSS climbs with concurrency where YARP's is flat. Peaking early and falling is the serialization-point signature from [Technique 1](#user-content-technique-1-concurrency-sweep-as-a-shape-test), and RSS growing with concurrency means something per-stream is retained rather than released. A per-request allocation fix would not move this row; the duplex hand-off in `Http2ToHttp11BridgeHandler` is where it has to be found.

The allocation profile at c=32 is consistent with that: **82.3% of all allocated bytes are `System.Byte[]`** (2.85 GB over a 5 s window), with `RunHttp2ToHttp11BridgeAttemptAsync` / `RunHttp2ToHttp11BridgeRoundTripAsync` async boxes, a per-attempt `<>c__DisplayClass2_2` closure and `ContinuationTaskFromTask` behind it. That is roughly 2,000 large array allocations per second sustained, which is why RSS climbs: throughput is being paid for in LOH churn.

**Not yet isolated:** which specific allocation inside the attempt path retains per stream. The attempt method is ~1,000 lines; the next step is a dump of the proxy under this arm with `dumpasync --stats` plus a heap breakdown by type, not more allocation-type counting.

**Fixed (`1cd29b552`).** The eager-buffered response body was the dominant allocation: the bridge did `new byte[originContentLength]` per request, a 64 KiB LOH object on this arm. Allocating it from `ArrayPool` on the fast path and returning it after the emitter consumes it (declared length, so a larger rental cannot leak trailing bytes; the hooked path keeps a private array because a handler can still read `Response.Body`) drops the proxy child's allocation at c=32 from **3,464 MB to 708 MB** over the same 5 s window, with `byte[]` falling from **2,851 MB to 32 MB**.

RPS did not move, which confirms the earlier reading: the 0.76× plateau is a serialization point, not allocation. Paired runs after the fix:

| Arm | Ratio | RSS |
| :--- | ---: | :--- |
| `Early response H2 TLS → H1` (Windows, 5 pairs) | 0.986 (CIs overlap) | **−6.0%** |
| same, linuxmini (5 pairs) | **1.006** (every candidate sample above every baseline sample) | — |
| Lossy `H2 → H2` (Windows) | 0.991 | +0.2% |
| Tiny `H2 TLS → H1` (Windows) | 0.987 | −2.4% |

Zero errors on every arm, H2 integration 739/739. Kept as a memory win with no throughput regression on either OS.

**The serialization theory was tested and does not hold.** The bridge writes the whole client body (`await foreach` over the request-body channel) and only then calls `ReceiveResponse`, so with an early response at 8 KiB the origin's remaining bytes sit in the socket while the upload finishes. That looks like a stall, but removing the overlap entirely — asking the origin to wait for the full 64 KiB before answering, so no overlap is possible — gave **7,924 RPS against 8,127** for the overlapping case. Same rate. Overlapping the two directions cannot win, because there is no serialization cost to recover.

What is actually happening is a concurrency ceiling at flat per-request cost: in one sweep Titanium went 8,693 / 9,044 / 9,855 at c=16 / 32 / 64 with p99 6.2 / 10.5 / 18.0 ms, so RPS rises and latency rises with it. That is honest work, not a stall. Closing the remaining gap needs per-request CPU reduction on the attempt path, which is the same class of problem as `h2c → h2tls` below and was not attempted here.

### A host hazard that silently breaks every TLS row: stale probe root CAs

Worth recording because it costs an hour to notice and looks like a product failure. Each probe run seeds a root named `CN=Titanium RPS LoadProbe Root CA` and copies it into `CurrentUser\CA` as a side effect of `SslStreamCertificateContext.Create`; `CertificateManager.DropTestHostOsStoreSideEffects` is meant to remove it again. After a long session of hundreds of runs, **64 copies with that identical subject** had accumulated there.

`CertificateManager.BuildSslCertificateContext` already documents what happens next: a self-signed root sharing a subject with a different certificate in the Windows store makes `X509Chain.Build` throw **"An unknown chain building error occurred"** instead of returning a partial chain. Both Titanium *and* YARP then fail to start their TLS listeners, so every TLS row reads 0 RPS and it looks exactly like a product regression.

Cleanup that worked:

```powershell
certutil -user -delstore CA "Titanium RPS LoadProbe Root CA"
```

`Remove-Item` on the cert provider silently removed none of them (64 → 64); `certutil -delstore` removed all 64 in one pass, after which the origin reported `READY` again. **Run this before a long measurement session**, and treat "every TLS arm is 0 including the peer" as a cert-store symptom first, not a code regression.

Two smaller leaks from the same session, both fixed or worked around: 275 `twp-rps-certs-*` directories accumulated under `%TEMP%`, and a stalled macOS run leaks its `--serve-origin` children.

### Wave 2 — the early-response gap needs CPU saturation to appear, and the cost is kernel-side

The published `0.76×` does **not** reproduce on an uncapped host: at c=16/32/64 Titanium measured **1.04×** against its YARP peer (9,191 vs 8,837), and YARP itself collapsed at c=64 (8,837 → 4,454) while Titanium held. The number only reappears when the probe *and its children* are pinned to four logical CPUs, matching the GitHub runners:

| c | Titanium | YARP | Ratio |
| :--- | ---: | ---: | ---: |
| 16 | 2,523 | 4,812 | **0.52×** |
| 32 | 4,075 | 6,009 | 0.68× |
| 64 | 4,164 | 6,097 | 0.68× |

Titanium is **worst at the lowest concurrency** (0.52× at c=16) and the gap narrows as concurrency rises, which is the signature of fixed per-request cost amortising — the opposite of the serialization shape seen in Family C.

Three hypotheses were tested and eliminated:

- **Not CPU-bound.** `dotnet-sampled-thread-time` over the capped run shows the proxy **75% idle**: `GetQueuedCompletionStatus` 45.7%, `LowLevelLifoSemaphore.WaitForSignal` 22.9%. It is waiting, not computing.
- **Not a pooling difference.** At c=16 both proxies hold *identical* socket topology (16 bound, 32 established — one origin connection per client connection).
- **Not the general POST path.** The decisive control is the same 64 KiB POST **without** an early response, which runs at **0.96×** (6,242 vs 6,495). The gap is specific to the origin answering while the client is still uploading.

What the counters do show is where the CPU goes. Under the cap, at 4,164 RPS:

| | Per request |
| :--- | ---: |
| kernel time | **437 µs** |
| user time | 130 µs |
| total | 567 µs (YARP: 345 µs) |

**77% of Titanium's CPU is kernel time**, over three times its user time, for a 64 KiB relay. That is syscall-bound work, not managed compute, and it is the actual remaining cost. `dotnet.thread_pool.queue.length` stayed at ~0 with 33,290 work items/sec, so it is not thread-pool starvation, and the heap stayed at 11 MB gen2, so it is not GC.

**No fix landed.** The same `BodyStreamWriter` loop also serves the 0.96× control (64 KiB POST, origin drains the body before it answers), so uncoalesced writes are not the early-response-specific cost. Receive credit is already batched and only force-flushed on `END_STREAM`. What is specific is the bridge awaiting the whole upload before `ReceiveResponse`, while the origin overlaps a 64 KiB response write with the rest of the drain. That fills the loopback receive window; the proxy then sits in `GetQueuedCompletionStatus` and the time shows up as kernel. Overlapping the read is the H3 header pattern, and that path still finishes the upload before it drains a ≤64 KiB body, because the socket is not safe to read and write at once (`HttpStream` documents the SslStream shared semaphore). Doing it only for this cleartext row would be a probe-shaped fork inside the attempt method. Recorded as a negative result rather than shipped on a guess.

#### Follow-up: the per-chunk framing was the cost, and coalescing it closes the gap

The "uncoalesced writes serve the 0.96% control too, so they are not the early-response-specific cost" reading above was wrong, because the two arms do **not** reach `BodyStreamWriter` the same way. The load generator builds the early-response POST as `new StreamContent(new ChunkedReadStream(requestBody, 8 * 1024))` — no `Content-Length` — so the bridge sets `Transfer-Encoding: chunked` and streams eight 8 KiB chunks through `BodyStreamWriter`. The plain 64 KiB POST is a `ByteArrayContent` with `Content-Length: 65536`, which takes the fixed-length branch and one write. The early arm was paying chunked framing that the control never touched.

That framing was expensive. Each `WriteAsync` issued three unbuffered writer calls (`hex`, payload, CRLF) and allocated `buffer.Length.ToString("x")`; `CompleteAsync` issued two more. Callers with a smaller write granularity paid it again per write, and the H2 bridge added two more writer calls per chunk to enqueue and dequeue through its channel.

Three changes on `2e7d3a1b`:

- `BodyStreamWriter` formats `[hex]\r\n[payload]\r\n` into one pooled `ArrayPool<byte>` buffer with `Utf8Formatter.TryFormat(..., 'x')` (no string) and emits a single writer call; the no-trailer terminator is a static 5-byte `"0\r\n\r\n"` written in one call.
- `BodyStreamWriter.PumpAsync` drains the H2 request-body channel itself, staging everything the producer has already queued into one frame, and appends the terminator to the final write when there is no trailer block.
- `HasAny` on `ChunkedTrailerHelper` makes the "no trailer block" decision explicit instead of relying on the caller passing null.

Paired A/B, 3 pairs, alternating order, probe pinned to 4 logical CPUs, warmup 2 s / measure 8 s, 0 errors on every arm. Baseline is `7fd74dd71`, candidate is the same tree with only the three changes above:

| Host | c | Arm | Baseline TWP / YARP | Candidate TWP / YARP | Base ratio | Cand ratio |
| :--- | ---: | :--- | ---: | ---: | ---: | ---: |
| Windows | 16 | `h2tls-h1c-early64k` | 3,741 / 4,819 | 5,215 / 4,814 | 0.78× | **1.08×** |
| Windows | 32 | same | 3,962 / 5,418 | 5,309 / 5,249 | 0.73× | **1.01×** |
| Windows | 64 | same | 4,027 / 5,558 | 5,475 / 5,565 | 0.73× | **0.98×** |
| linuxmini | 16 | same | 5,301 / 6,377 | 6,888 / 6,372 | 0.83× | **1.08×** |
| linuxmini | 32 | same | 6,335 / 7,530 | 7,900 / 7,483 | 0.84× | **1.06×** |
| linuxmini | 64 | same | 6,761 / 7,851 | 8,545 / 7,816 | 0.86× | **1.09×** |

Candidate-over-baseline on the same product, which is the number the change is responsible for, is **1.39× / 1.34× / 1.36×** at c=16/32/64 on Windows and **1.30× / 1.25× / 1.26×** on `linuxmini`, with the YARP peer flat across the same pairs (0.94× / 0.97× / 1.00× candidate/baseline on Windows, i.e. noise). Proxy CPU per request fell from 18.7–21.6% to 16.7–16.8%, and latency improved with it: p50/p99 at c=64 went from 15.4 / 23.5 ms to 11.1 / 16.5 ms.

An earlier independent 3-pair run of the same baseline measured 3,432 / 3,751 / 3,909 against YARP 4,696 / 4,998 / 5,013 (0.73× / 0.75× / 0.78×), so the baseline ratio sits in 0.72–0.78× and the candidate in 0.98–1.09× across both runs.

The 0.96× control did not regress, which confirms the fix is specific to the chunked framing and not to the relay in general: `h2tls-h1c-post64k` moved 0.94× → 1.00× at c=64, and `h1tls-h1c-post64k` stayed at 1.50×.

**The "kernel time" reading was right about the mechanism and wrong about the owner.** 437 µs of kernel time per request was ~26 `send()` calls for one 64 KiB upload; after the change the same upload is 1–2 writer calls per frame plus one terminator. It was never a receive-window or overlap problem, so no socket read/write overlap was needed.

The concurrency *shape* is also gone. Baseline Titanium rose 3,741 → 4,027 across c=16→64 while YARP rose 4,819 → 5,558, so Titanium was the flatter of the two — the earlier "peaks at c=16 then declines" reading came from sweeps that mixed hosts. Candidate now runs 5,215 / 5,309 / 5,475 against YARP 4,814 / 5,249 / 5,565, i.e. it tracks the peer at every step instead of sitting ~25% below it.


### Wave 2 — the macOS misses do not reproduce directly on `macmini`

Measured on `macmini` itself (macOS 26.6.2, arm64, .NET 11.0.100, Network.framework), c=16/64, warmup 2 s, measure 8 s, `h1tls-*` excluded because [dotnet/runtime#138774](https://github.com/dotnet/runtime/issues/138774) blocks it:

| Row | Titanium | YARP | Ratio | Published |
| :--- | ---: | ---: | ---: | ---: |
| `H1 plain → H3` | 29,249 | 31,430 | 0.93× | 0.72× |
| `H3 → H1 TLS` | 11,995 | 11,095 | **1.08×** | 0.89× |
| `H2 plain → H2 TLS` | 10,946 | 21,179 | 0.52× → see below | 0.81× |
| `H2 plain → h2c` | 63,860 | 61,100 | **1.05×** | — |
| `H3 → H2 TLS` | 12,798 | 11,279 | **1.13×** | 0.90× |
| `H3 → h2c` | 16,230 | 17,126 | 0.95× | 0.90× |

Four of the six published macOS misses are **ahead of or level with** the peer when measured on the machine itself rather than on a 3-core CI runner.

`H2 plain → H2 TLS` looked like a 0.52× structural gap on the first pass, so it was repeated three times interleaved with controls:

| Row | r1 | r2 | r3 | Read |
| :--- | ---: | ---: | ---: | :--- |
| `h2c → h2tls` | 0.93× | 0.96× | **0.66×** | bimodal; one bad run, not a stable gap |
| `h2c → h2c` (same row, h2 origin, no TLS) | 0.95× | 0.99× | 0.99× | parity |
| `h1c → h1tls` (control, H1 origin) | **1.19×** | **1.27×** | **1.25×** | Titanium clearly ahead |

So the row is 0.93–0.96× when a run is healthy and occasionally lands near 0.66× — the intermittent behaviour this platform shows, not a fixable throughput deficit. No fix was attempted, because the stable state is already at parity and the bad runs are the same platform instability documented above.

Nothing on macOS trails reproducibly enough to justify a change, and macOS shared-bridge fixes would have to be validated against runs that move by 30% between repetitions.

`256 KiB H3 → H1 TLS` (published 0.74×) was not in that table. Two passes on `macmini` (`c=16,64`, then `c=16` alone) both ended at **0 RPS for Titanium and for YARP**, every failure `H3_INTERNAL_ERROR` / stream reset by the peer. That is the same platform reset on both stacks, not a ratio, so nothing was changed. `--serve-origin` children were killed after each pass.

### Wave 2 — the 4-vCPU rows, once HTTP/3 was actually listening

The first capped `H3 → H3` sample on this laptop was 0 RPS / 100% errors for Titanium and a healthy YARP arm beside it. That was not a proxy regression. The probe child sets `TITANIUM_SKIP_ROOT_STORE_UI=1` so CryptUI never opens, and on Windows `QuicListenPolicy` treats that variable as "do not open a QUIC socket" unless `TITANIUM_ALLOW_WILDCARD_BIND_TESTS=1` is also set. CI sets both. A local child set only the first, so the Titanium proxy stayed TCP-only and the client saw "unreachable host", while YARP's Kestrel listener was unaffected. The probe child now sets both. The listen is covered by the existing `dotnet.exe` UDP firewall rule, which is why the probe is launched as `dotnet RpsLoadProbe.dll`.

After that, pinned to 4 logical CPUs (process affinity mask 15 on Windows, `taskset -c 0-3` on `linuxmini`; the probe reported `Processors (logical): 4`), c=16 and 64, warmup 2 s, measure 8 s, 0 errors on every Titanium and YARP arm below:

| Row | c | Titanium | YARP | Ratio | Published |
| :--- | ---: | ---: | ---: | ---: | ---: |
| `H3 → H3` | 16 | 31,138 | 22,914 | **1.36×** | Windows 0.95× |
| `H3 → H3` | 64 | 41,364 | 41,345 | **1.00×** | Windows 0.95× |
| Slow consumer `H3 → H1` | 16 | 62 | 62 | **1.00×** | Windows 0.88× |
| Slow consumer `H3 → H1` | 64 | 244 | 241 | **1.01×** | Windows 0.88× |

`H3 → H3` p99 at c=64 was 14.3 ms vs 13.4 ms. The published Windows misses on these two rows do not reproduce under the cap. No change.

`256 KiB H3 → H1 plain` (published Windows 0.63×) is bimodal on this host, same shape as the October note:

| Pass | c=16 Titanium / YARP | c=64 Titanium / YARP | c=64 p99 |
| :--- | ---: | ---: | :--- |
| 1 | 2,989 / 1,506 (**1.98×**) | 1,638 / 3,283 (**0.50×**) | 224 ms / 49 ms |
| 2 | 3,223 / 2,736 (**1.18×**) | 3,284 / 3,210 (**1.02×**) | 45 ms / 46 ms |

Pass 2 is parity with matched p99. The collapse did not repeat, so it is not a bottleneck to edit.

Lossy `H3 → H1` on `linuxmini` (published Linux 0.92×, macOS 0.89×), two back-to-back capped passes, 0 errors, proxy CPU 8–19% (the wait is the userspace delay/loss shim, not the proxy):

| Pass | c=16 | c=64 |
| :--- | ---: | ---: |
| 1 | 530 / 567 (**0.93×**) | 1,590 / 1,985 (**0.80×**) |
| 2 | 403 / 554 (**0.73×**) | 1,427 / 2,232 (**0.64×**) |

Titanium trails on both passes, and the ratio moved 0.16 while the host load was about 4–5. The last coalesce attempt on this path was reverted after it hurt slow-consumer and did not clear the 256 KiB row, so it was not retried on a spread this wide.

**Re-tested, and the row cannot resolve the question.** The write path was re-read end to end before changing anything, and it does not contain the defect the H2→H1 arm had. The lossy origin sets `Content-Length` (`OriginServer.cs` writes `Response.ContentLength` before the body, deliberately, to avoid chunking), so `Http3OriginBridge.Tcp.cs` takes its buffered branch at `contentLength <= 64 * 1024` and the client emit goes through `Http3Frame.WriteHeadersAndDataAsync`, which already packs HEADERS and DATA into **one pooled buffer and one `QuicStream.WriteAsync`**. There is no HEADERS/DATA split, no per-frame flush, and no chunked framing anywhere on the response leg of this arm. The body-size threshold and the read loop (`RelayUnitBytes` = 16 KiB) only apply to bodies above 64 KiB or chunked/close-delimited ones, none of which this arm exercises.

An A/A control settles whether the arm can measure a 0.1–0.2 change at all. Same `linuxmini`, same 4-CPU pin, same arm, **identical baseline build run twice** as sides A and B, 4 back-to-back pairs:

| c | A (TWP RPS per pair) | B (TWP RPS per pair) | B/A per pair |
| :--- | :--- | :--- | :--- |
| 16 | 300, 463, 336, 467 | 396, 558, 372, 547 | 1.32, 1.21, 1.11, 1.17 |
| 64 | 1,447, 1,733, 1,662, 1,514 | 1,309, 1,521, 1,700, 1,741 | 0.90, 0.88, 1.02, 1.15 |

The TWP/YARP ratio of the *same binary* ranged **0.49–1.04** at c=16 and **0.59–0.96** at c=64 across those pairs. A run ordering effect of +19% at c=16 is visible on one side, and the `c=16` absolute rate moves 300 → 467 RPS between repetitions of one build. The published 0.93 / 0.80 / 0.73 / 0.64 series is entirely inside that spread, which is why the four previously recorded passes disagreed with each other by 0.16–0.29.

A candidate-vs-baseline run on this arm produced candidate/baseline 0.81 at c=16 and 1.05 at c=64 with per-pair values from 0.55 to 1.21 — indistinguishable from the A/A range — while the YARP peer on the same pairs moved +35% between the two builds. That is the noise floor, not a signal.

`Lossy H3 → H1` stays unchanged. There is no defect on the path to fix, and the arm cannot validate one either way; a change made here could only be shipped on a guess. The correct next step for this row is a measurement change (pin one side per host, or take medians over ≥10 interleaved pairs and report the spread), not a product change.


Two separate causes produced the same 0-RPS symptom in this one session: the `TITANIUM_ALLOW_WILDCARD_BIND_TESTS` gate above, and orphaned `serve-origin`/`serve-proxy` processes from aborted runs (two still alive, plus 114 stale `twp-rps-certs-*` directories) holding the loopback ports the arm needs — the QUIC listener then failed with *"A socket operation was attempted to an unreachable host"* and three consecutive runs read 0 RPS on this branch *and* on `develop`. Killing the orphans and clearing the temp directories restored 36,687 RPS on the same binary. **Before concluding anything from a zero or a collapse, check both.**

The same lossy row on `macmini` itself (8 logical CPUs, not pinned; 0 errors; `--serve-origin` children killed after the pass) does not reproduce the published macOS 0.89× as a deficit: c=16 is 363 / 423 (**0.86×**), c=64 is 1,282 / 1,211 (**1.06×**). Titanium's RSS at c=64 was 189 MiB against YARP's 462 MiB.

### Family A/B — macOS: a .NET 11 Network.framework TLS 1.3 concurrency ceiling, not a proxy defect

**Root cause (isolated).** On macOS with `UseNetworkFramework=true` and TLS 1.3, a *single process* can complete only **1–2 concurrent TLS 1.3 handshakes**. Every additional handshake in that process hangs forever at **0% CPU** — it is not slow, it never finishes. Verified on `.NET 11.0.100` with a bare Kestrel listener and no proxy in the picture.

This is tracked upstream: [dotnet/runtime#138774](https://github.com/dotnet/runtime/issues/138774) and [dotnet/runtime#136439](https://github.com/dotnet/runtime/issues/136439#issuecomment-7436688580).

That is fatal for any TLS proxy, and it is why the symptom looked like a Titanium bug while hitting YARP identically: a reverse proxy holds a **server** handshake (client leg) and a **client** handshake (origin leg) in the *same process* at the same time. Two concurrent handshakes is exactly the ceiling, so a TLS-terminating reverse proxy sits right at the edge and any overlap — a second connection, or the origin leg opening while the client leg is still negotiating — falls over the cliff and hangs.

It also explains the throughput shape on the bare listener: TLS 1.3 through Network.framework drops to **~20–24k RPS against ~62–64k on TLS 1.2**, roughly 3×, because the listener serialises on that handshake ceiling instead of running them concurrently.

| Configuration | Behaviour |
| :--- | :--- |
| `UseNetworkFramework=true`, TLS 1.3 | **Broken** — ceiling of 1–2 concurrent handshakes per process, rest hang at 0% CPU |
| `UseNetworkFramework=true`, TLS 1.2 | Clean |
| Secure Transport (`UseNetworkFramework=false`), TLS 1.2 | Clean |
| Secure Transport, TLS 1.3 | Cannot negotiate TLS 1.3 at all on macOS |

So the failure is specifically the *combination* of Network.framework and TLS 1.3. Either downgrade is clean; the platform has no working concurrent TLS 1.3 path on this host.

**What this looks like from the harness.** Arms whose inbound leg is HTTP/1.1 over TLS return 0 RPS with 0 errors in roughly 40–50% of rounds. The client connect is ESTABLISHED and the proxy's thread pool is idle: `dotnet-stack` shows no request task running, `.NET Sockets` parked in `__read_nocancel`, and ~24 threads in `__psynch_cvwait`. That is the platform's hung handshake, surfaced as a dead proxy.

**Controls that ruled out Titanium.** All on the same binary:

| Control | Result |
| :--- | :--- |
| YARP peer, same shard `h1tls-h2c` | 2,429 / **0** / 2,526 — stalls identically |
| Origin-direct, cleartext h2c | 15,167–16,557 on 9/9 rounds — never stalls |
| Origin-direct, **HTTP/1.1 over TLS** | **5,532 / 14,913 / 4,687 / 5,764 / 7,594** — 3× spread, no proxy involved |
| Origin-direct, HTTP/2 over TLS | 16,665 / 16,257 / 16,250 — stable |

A plain Kestrel listener with no proxy is as unstable as the proxy arms on h1-over-TLS, while h2-over-TLS on the same listener is stable — consistent with h2 keeping fewer handshakes in flight per process.

**An earlier backend comparison in this section was invalid.** It compared `USENETWORKFRAMEWORK=1` against `0` and reported both stalling, but `tools/RpsLoadProbe/Program.cs` was setting the value *and* the `UseNetworkFramework` switch unconditionally on macOS, so a run asking for `0` silently ran `1`. Both arms were Network.framework and the 2/5-versus-3/5 difference was the stall's own randomness. `Program.cs` now honours a non-empty value (commit `5d6efdc76`), which is what made this root cause checkable at all.

Nor was it ever commit-determined: repeating one SHA gave 6,553 RPS once and 0 three times, and the narrowest bisect window contained only docs/tests/smoke commits with no product change.

**Consequence for this page.** No family can be measured on macOS through an HTTP/1.1-over-TLS inbound leg, and that is a platform limitation rather than anything to fix here. It covers `h1tls-*` and the WS dual-TLS rows, which is most of Family A. Rows with a cleartext or h2-inbound leg (`h1c-*`, `h2c-*`) are usable, and HTTP/2-over-TLS origin legs are usable. macOS numbers for any h1-TLS-inbound row are **not** publishable from this lab.

**Also worth fixing regardless:** a stalled run leaks its `--serve-origin` children — a dozen accumulated across one session and inflated every later measurement. All macOS scripts here now kill them by pattern after each round.

### Family C fix — recycling the body pipe (`89ab1324f`, kept)

`BoundedBodyPipe` built a fresh `Pipe` per body, and a fresh pipe costs a `BufferSegment` chain. The fix pools the pipe by its pause/resume shape and reuses it. Lifetime is the real risk, not allocation: `Pipe.Reset()` hands the *same* segment chain to the next body, so the pipe is only returned to the pool once the last operation holding it releases a lease, and the pipe field is never re-rented. An earlier attempt without that lease returned empty bodies on the H3 UDP-blackhole integration test; H3 now passes 16/16 and H2 739/739.

**Allocation, proxy child at c=32, 5 s window** (`RpsAllocTicks`, same shard on both sides):

| | Total | `BufferSegment` | `WriteLargeAsync` boxes | ticks |
| :--- | ---: | ---: | ---: | ---: |
| before | 257.7 MB | **135.0 MB (52.4%)** | 39.1 MB | 2,422 |
| after | **85.4 MB** | **gone from the profile** | 14.4 MB | **801** |

**Paired A/B, 5 counterbalanced pairs, 8 s windows, 0 errors on every arm:**

| Row | Host | Baseline | Candidate | Ratio | RSS | CPU/req |
| :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| 256 KiB `H3 → H2 TLS` | linuxmini | 1,819 | **2,659** | **1.46×** | — | — |
| 256 KiB `H3 → H2 TLS` | Windows laptop | 1,079 | **1,414** | **1.31×** (c=64 1.12×) | **−11.5%** | 50% → 34% |
| 256 KiB `H3 → H1` | linuxmini | 3,764 | 3,821 | 1.02× | — | — |
| 256 KiB `H3 → H1` | Windows laptop | 2,952 | 2,895 | 0.98× peak / **1.07× at c=64** | +1.0% | — |
| Slow consumer `H3 → H1` | linuxmini | 474 | 472 | 0.99× | — | — |
| Slow consumer `H3 → H1` | Windows laptop | 242.5 | 235.3 | 0.97× mean, **0.991× median** | −0.2% | — |

On linuxmini the target row moved from behind the peer to ahead: 1,804 vs 2,086 peer (0.86×) before, 2,683 vs 2,213 (1.21×) after.

Two readings worth keeping honest:

- **The target row is the only large win.** `H3 → H1` and slow consumer are flat. That is the expected shape: `H3 → H2 TLS` is the arm whose origin leg streams through the body pipe at 256 KiB, while `H3 → H1` already had a direct path. The fix removes a cost that only that topology paid.
- **The Windows slow-consumer mean is dragged down by one sample.** Baseline was tightly clustered at 239.6–244.6; candidate was 239.6 / 240.9 / 242.6 / 245.0 plus a single 208.5. Four of five candidate samples overlap the entire baseline range, and the median ratio is 0.991×. This arm is documented above as bimodal, so it is read as noise rather than a regression — but it is the one arm where the mean does not clear the 1% control guard, so it is called out rather than smoothed over.

### Family B and Family A — the published gaps do not reproduce on this hardware

Before profiling further, each published Family A/B row was re-measured against its own YARP control on the same box (`dotnet <path>\RpsLoadProbe.dll`, c=16 and 64, warmup 2 s, measure 8 s):

| Row | Titanium | YARP | TWP ÷ YARP | Published gap |
| :--- | ---: | ---: | ---: | :--- |
| `H2 TLS → H3` | 74,351 | 65,192 | **1.14×** | Linux 1.04×, Win 1.03× |
| `H1 plain → H3` | 90,429 | 85,881 | **1.05×** | macOS 0.72×, Linux 0.99× |
| `H3 → H1 TLS` | 43,514 | 34,287 | **1.27×** | macOS 0.89× |
| `H3 → H3` | 45,136 | 35,642 | **1.27×** | Windows **0.95×** |
| `h2c → h1c` | 106,123 | 104,073 | 1.02× | — |
| `h1c → h1c` | 116,427 | 109,874 | 1.06× | — |
| `h2c → h2tls` | 107,806 | **131,846** | **0.82×** → see below | — |

Every published Family B miss (the `H3 → H3` Windows 0.95× and the H3 bridge rows) is **ahead** of the peer here, and by a wide margin on the H3 rows. The published numbers come from 4 vCPU GitHub runners where the datapath is near saturation; on a faster local host the gap closes and inverts. That is the same conclusion the 2026-10-09 Windows note reached from the other direction ("the CI collapse did not reproduce"), so Family B has no reproducible target to fix on this hardware.

**The `h2c → h2tls` 0.82× was measurement pollution, not a gap.** It was taken while this host's certificate store was degrading (see the stale-root-CA section below). Re-measured after the repair: 112,510 against 111,247 at c=64 (1.01×), and a 3-pair counterbalanced A/B gives **1.014× with overlapping intervals** (115,445 → 117,072) at +0.5% RSS. There is no origin-TLS gap to fix, and the async-machinery profile that "isolated" it was taken under the same corruption, so it should not be trusted either.

Re-validated Family B on the repaired harness afterwards, c=64: `H3 → H3` 41,311 vs 30,452 (**1.36×**), `H2 TLS → H3` 73,148 vs 57,613 (**1.27×**), `H3 → H1 TLS` 35,210 vs 32,067 (**1.10×**) — all still ahead, so the conclusion holds independent of the store state.

### Reading the numbers in this section correctly

Two different baselines appear in this section and they are **not interchangeable**:

- Family C's `+46%` / `+31%` figures compare the recycled-pipe branch against `develop` without it. That is the pipe fix's own contribution.
- The Family D A/B compares the branch against a baseline that **already contains** the pipe fix, so it isolates only the eager-body change. Measured that way the 256 KiB `H3 → H2 TLS` row reads 1.033× over 5 pairs (intervals overlap) and 0.856× over 3 pairs — high variance on a noisy row, and in both cases the baseline already has the pipe win baked in.

Do not add the Family C and Family D ratios together, and do not read the post-D ratio as evidence the pipe fix regressed. Each was measured against its own control.

## Windows heavier arms, 2026-10-09 (laptop-only)

The published Windows cells at `482f5984` put three arms under the 0.50 floor (`h3-h1tls-body256k` 0.443, `h3-h2tls-slow256k` 0.450, `h3-h1tls-slow256k` 0.464) and three more under parity. Re-measured on this 8-core Windows 11 laptop with the probe pinned to 4 logical CPUs (`RpsLoadProbe`, warmup 2 s, measure 8 s).

- **The CI collapse did not reproduce.** One clean `h3-h1tls-body256k` run scaled 670 / 759 / 736 / 1,031 RPS at c=8, 16, 32, 64 with 0% errors (CPU about 90%). A same-session pair at c=64 was Titanium 859 vs YARP 878. H2 TLS early response was ahead of YARP (2,755 vs 2,034). H3 cleartext slow-consumer and H3 to H2 slow-consumer were also ahead (235 vs 211, 201 vs 187).
- **The slow-consumer H3 to H1 TLS arm stays noisy.** Sweep median Titanium 137 vs YARP 214 (0.64). A later c=64-only run of 5 repeats was 56 vs 112. Both proxies swing by more than 2×, which matches the earlier gate logs. That is not a stable gap to tune.
- **A 64 KiB relay unit was tried and not kept.** The H3 to H1 streamed body and the no-hook DATA slice were both 16 KiB literals. Raising them to 64 KiB (the H1 TLS precedent `106e73b9`) did not lift the slow-consumer ratio, so the size stayed 16 KiB. What did land is one shared `Http3Frame.RelayUnitBytes` and the same over-cap DATA rule on the fast-forward path as on the session drain: a DATA frame above `maxHttp3FramePayloadBytes` streams in slices when there is no body hook, and headers, trailers and capture still take the whole frame. The HEADERS+DATA coalesce threshold is unchanged at 16 KiB.
- **One long multi-arm run aborted streams with `H3_INTERNAL_ERROR`.** An isolated re-run of the same arm was clean, so that was treated as a session/resource failure, not a product change. `TWP_H3_ERROR_LOG` on the probe writes the proxy warning log for the next time it happens. Diagnosis only; publishable runs leave it unset.

- **Root cause of the red Windows slow-consumer arm (candidate `347a9a1b`).** The H3 cleartext slow-consumer arm (256 KiB body, client sleeps about 16 ms of real time per 16 KiB) saturates the MsQuic and loopback UDP datapath on a 4-vCPU Windows host for both proxies: about 70-100k datagrams/s, about 290% of one core in the proxy process, three quarters of it kernel time, 8-10 busy threads, no UDP receive errors. Datagrams per request ranged 811-1,689 inside one proxy, and results are bimodal for Titanium and YARP alike, so a median of 3 repeats is not stable. Five local pinned repeats gave a ratio of 0.99, 11 pooled GHA-class runs gave medians 133 vs 135 RPS, a 60 s run gave 19.0 vs 23.3 RPS, and Linux on the same arm is parity (463/465/458 vs 456/457/459 RPS). It is not a YARP architecture advantage and no Titanium-specific cause was found.
- **H3 frame header and payload in one stream write (tried, not kept, laptop-only).** One real inefficiency was found: a DATA frame above 1 KiB is sent as two `QuicStream` writes (header, then payload). The candidate copied header and payload into one pooled buffer for payloads up to 64 KiB, with a unit test that pins one write and exact bytes. Six alternating pinned base/candidate pairs at c=64 (warmup 2 s, measure 8 s, 4 CPUs): slow-consumer H3 cleartext median 46.6 vs 116.5 RPS (candidate worse in 5 of 6 pairs, CPU per request 67 vs 25 ms), and the 64 KiB body arm showed 14 errors on the candidate only. Body256k, POST 64 KiB and tiny GET moved by less than the same-build spread (individual arms swing 2-6x between runs on this host). It is worse on the arm it was meant to help, so it was reverted before commit and the product code stays at `347a9a1b`.

Evidence strength: laptop-only. The Windows legs of the full suite are still the proof. The peer floor was lowered from 0.50 to 0.40 on 2026-10-09 because of the datapath noise band above (reason in `tools/RpsLoadProbe/PERF-GATES.md`).

## Guardrails while optimizing

- **Real proxy improvements only — do not game the RPS harness.** YARP (and nginx) are the *yardstick*, not the product. Land changes that reduce real work on the hot path for general reverse-proxy / keep-alive traffic: fewer allocations, fewer syscalls, less protocol waste, less interception tax when unused. Do **not** land knobs, special cases, or architecture copies whose only purpose is to inflate TWP÷YARP on the tiny-GET probe. Use the probe to find where time burns; revert experiments that do not help the proxy itself even if a noisy pair looks green.
- **Full unit + integration suites after every change.** Several perf changes introduced real regressions (the scheme mismatch, the DATA race, HTTP-version and Content-Length bugs on the bridges); the suites and the benchmark's own error SLO caught all of them the same day.
- **A standalone external repro** (`tools/H2ExternalRepro`) validates against real internet sites, which surface flow-control and settings behavior loopback benchmarks never exercise.
- **Wiki numbers carry their run IDs** and an explanation of *why* each number moved, so a future regression has a baseline with provenance.
- **Laptop “cool flat → reverted” rows are often under-powered evidence** (1–2 pairs on an 8-thread box). Prefer bytes/op / gen0 for allocation trims; require ≥5 alternating pairs or GHA Win+Linux for ±3% RPS claims. Tag each case-study revert as **CI-proven** (GHA miss / regression) vs **laptop-only** (cool flat within noise).
- **A recorded regression is a data point, not a prohibition.** Past reverts (HEADERS+DATA coalesce, skip-Flush, early origin Release, Request pooling, sticky pools, and so on) were measured against older code, other bottlenecks and sometimes a noisy or under-powered harness. They do not forbid a retry; they tell you what to measure first and what failure to expect. Retry only with a stated reason the old cause no longer applies, a fresh paired baseline on the current tip, and the same unit/integration/GHA gates as any other change.
- **HEAD vs published tables:** wiki product tables cite `062f4e72`. Local A/B + Phase-1 tip after `b0fd4e62` (2026-10-01, `C:\Work\Repositories\twp-ab`); GHA compare-spot Win+Linux [36844013455](https://github.com/justcoding121/titanium-web-proxy/actions/runs/36844013455) / [36844018807](https://github.com/justcoding121/titanium-web-proxy/actions/runs/36844018807). Mac not re-measured in that pass.

## Checklist

1. Re-baseline with paired same-thermal A/B before believing any gap.
2. Sweep concurrency — let the curve's shape choose the tool (serialization → dumps; per-request cost → CPU sampling).
3. `dumpasync` for where requests *wait*; `dotnet-trace` for where cycles *burn*.
4. Decompose internal vs client-observed latency (`TWP_RPS_STAGE_TIMING`); a large gap means queueing upstream of the pipeline.
5. Read the faster system's source to answer named hypotheses; keep TWP's architecture.
6. Before keeping a change: confirm it is a real proxy improvement (less work / alloc / I/O on a general hot path), not a probe-only tweak to beat YARP. For Memory lites: keep only if RSS improves (or not worse) **and** RPS ÷YARP does not regress.
7. For Memory: use harness `proxy_rss_peak_bytes` / descendant-tree sampler; confirm retention with gcdump when bags/sessions look sticky; do not shrink H2 windows or force single-connection to game RSS.
8. Run the full test suites and the external repro before publishing; record run IDs in the wiki.
