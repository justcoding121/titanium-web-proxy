> **For contributors** — how throughput is measured and profiled with `RpsLoadProbe` and the .NET diagnostics tools; not required reading for operators or .NET library users.

This page is the measurement playbook behind the numbers on the [Performance](Performance) page. It covers the load harness, the rules that keep a local measurement honest, and four profiling techniques: a concurrency sweep that tells you which tool to reach for, async dumps for *where* requests wait, per-stage latency decomposition, and CPU sampling for *where* cycles burn. Follow it in that order — the cheap shape test usually decides the question before a profiler is attached.

## Contents

- [The measurement harness](#user-content-the-measurement-harness)
- [Controlling measurement noise](#user-content-controlling-measurement-noise)
- [Technique 1: concurrency sweep as a shape test](#user-content-technique-1-concurrency-sweep-as-a-shape-test)
- [Technique 2: async dumps — find where requests wait](#user-content-technique-2-async-dumps--find-where-requests-wait)
- [Technique 3: per-stage latency decomposition](#user-content-technique-3-per-stage-latency-decomposition)
- [Technique 4: CPU sampling](#user-content-technique-4-cpu-sampling)
- [Guardrails while optimizing](#user-content-guardrails-while-optimizing)
- [Checklist](#user-content-checklist)

## The measurement harness

All throughput work starts from [RpsLoadProbe](https://github.com/justcoding121/titanium-web-proxy/tree/develop/tools/RpsLoadProbe):

- Each **arm** is one topology: client protocol × origin protocol × TLS/cleartext × reverse/MITM (e.g. `twp-reverse-http2-cleartext` = H2 TLS client → H2→H1 bridge → cleartext H1 origin).
- Every TWP arm has a **control arm** — the managed reverse peer, and the native peer where it can run the path — hosting the *identical* workload in the same session, so both sides see the same machine state.
- Every `--ramp` arm is **three OS processes** (parent load generator + origin child + proxy child) with a parent-seeded loopback CA (`TWP_RPS_CERT_DIR`). Combined `--serve` is debug-only. Absolute RPS from older combined TLS/QUIC-origin cells is not comparable to split runs — prefer TWP÷peer ratios.
- The probe **ramps concurrency** (typically c=8→64) and reports **sustainable RPS**: the last concurrency step that still met the error-rate and p99-latency SLO. A ramp that grows RPS but blows p99 is a queue, not throughput.
- Results land in timestamped CSVs under `tools/RpsLoadProbe/results/`. Publishable [Performance](Performance) tables cite **GitHub Actions** run IDs (median of 3 on matched 4 vCPU / 16 GiB runners); a cool paired local A/B is what proves a win before CI re-measurement.

```powershell
# one suite
pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare-bridges
# one arm, custom ramp (apphost, not `dotnet <dll>` — the child processes re-exec the host)
tools/RpsLoadProbe/bin/Release/net10.0/RpsLoadProbe.exe --ramp --mode reverse-http2-cleartext `
  --concurrency 8,16,32,64 --warmup-sec 2 --duration-sec 5 --results-dir tools/RpsLoadProbe/results
```

## Controlling measurement noise

On a laptop, thermal throttling dominates everything else: the *same* arm can measure 23k, 11k, and 51k RPS in one afternoon depending on accumulated heat. Rules that keep conclusions honest:

- **Compare only within one back-to-back session.** Never compare a number from this run against a number from an hour ago.
- **Prefer TWP÷peer ratios over absolutes.** The control arm soaks up the same throttling.
- **For a targeted A/B question, run the two arms paired**: cooldown (~2 min idle), arm A, arm B immediately after — and alternate which goes first across repeats so heat bias cancels. The two arms should differ by exactly one flag; if they differ by more, the ratio answers a different question.
- If an arm's ratio looks newly bad, **re-measure before profiling** — several "regressions" were heat.
- **Gate before publishing:** optimize against cool paired ratios locally. After a cool win, re-measure on matched Windows+Linux GHA (`workflow_dispatch` [RPS saturation](https://github.com/justcoding121/titanium-web-proxy/actions/workflows/rps-saturation.yml)). For wiki-grade `compare-product` / bodies / arch, dispatch **comparison-group** `arm_shard` partitions (`1/3`…`3/3`, etc.) on the **same SHA**, then paste with `-RunIds` / multi-run heavier union. Prefer TWP÷peer ratios; do not mix absolute RPS across shards.

## Technique 1: concurrency sweep as a shape test

Cheapest tool with the highest information density. Run the arm at c=1 and at c=64 and look at the *shape*, before reaching for any profiler:

| Observation                                                  | Meaning                                                                                                               |
| ------------------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------- |
| Slow at c=1 and c=64 by the same factor                      | Per-request cost (allocations, crypto, syscalls) — go CPU-profile it                                                  |
| **Faster** at c=1 but flatlines while the control arm scales | A **serialization point** — something processes streams one at a time; profilers of per-request cost will mislead you |
| Scales to a cliff, then errors/SLO failures                  | Resource exhaustion or a convoy (locks, pool limits, flow-control windows)                                            |

The middle shape is the expensive one to diagnose, and the fastest to rule out. When TWP leads the peer at c=1 but plateaus while the peer keeps scaling, the request path is fine and the defect is wherever work is handed off between streams — a shared writer, a lock taken once per stream, a dispatcher that runs the per-stream handler inline on the connection loop. Chasing allocations at that point wastes a session; go straight to Technique 2 and count parked continuations.

## Technique 2: async dumps — find where requests wait

CPU profilers show where cycles burn; under async I/O the bottleneck is usually where requests **park**. Capture the async state machine population under load:

```powershell
# must be a Full dump; a mini dump lacks the heap metadata dumpasync needs
dotnet-dump collect -p <proxy PID> --type Full
dotnet-dump analyze <dump file>
> dumpasync --stats
```

Read the histogram of parked continuations. The signature to look for is a large population of in-flight requests waiting on **one** object — a `SemaphoreSlim` taken per stream, a write lock, a single reader loop — which is a convoy: throughput is capped at whatever that one owner can drain, and concurrency only deepens the queue. A side signal is high *system* CPU from many tiny socket writes, or a `Monitor`/`SemaphoreSlim` frame dominating the sampled stacks while the thread pool sits idle. Confirm the shape with the sweep from Technique 1 before changing code: a convoy and a per-request cost problem look identical in a ratio and nothing alike in a dump.

## Technique 3: per-stage latency decomposition

When internal work looks fast but clients still see high latency, decompose the request path instead of guessing. The proxy already captures per-request milestones when `EnableRequestTimingCapture` is set (see [Request timing](Home#user-content-request-timing)), and RpsLoadProbe has an opt-in collector that aggregates them under load:

```powershell
# any non-empty value enables; a path (length > 1) writes reports to that file
$env:TWP_RPS_STAGE_TIMING = "C:\temp\stage-timing.log"
```

`StageTimingCollector` subscribes to `AfterResponse`, buckets `HttpRequestTiming` durations (client read, connection wait, request send, TTFB, delivery, total), and prints p50/p90/p99 per stage every 20 s. Subscribing to `AfterResponse` disables the no-interception fast path, so this must stay out of publishable runs.

The decisive read is the gap between the internal pipeline and what the client observes. If the instrumented pipeline reports a per-request median in the tens of microseconds while clients see milliseconds, the missing time is **queueing before the pipeline** — the admission or dispatch path, not the request body of work — and no amount of allocation tuning inside the pipeline will move it. Likewise, a stage whose p50 is flat while its p99 grows with concurrency is signalling a queue; a stage that grows in p50 with concurrency is signalling CPU saturation. The same collector separates "proxy is slow" from "origin leg is slow" without touching the origin.

## Technique 4: CPU sampling

For arms where the sweep says "per-request cost" or "saturation", attach the sampler during a long window. The ramp's default 5–7 s steps are too short to attach to, so use a single-concurrency run of ~150 s:

```powershell
tools/RpsLoadProbe/bin/Release/net10.0/RpsLoadProbe.exe --ramp --mode <arm> --concurrency 64 `
  --warmup-sec 2 --duration-sec 150 --results-dir tools/RpsLoadProbe/results/profiling
# ramp logs print: attach: split origin pid=… proxy pid=…
# in a second shell, on Windows/macOS:
dotnet-trace collect -p <proxy PID> --profile dotnet-sampled-thread-time --duration 00:00:25
# on Linux, for kernel frames and native libraries:
perf record -F 999 -g -p <proxy PID> -- sleep 25
```

A CPU sample is a *confirmation* tool, not a discovery tool. Read it as three shares: **TWP-owned frames**, **runtime and library frames** (BCL, TLS, GC, JIT, thread pool), and **kernel frames** (syscalls, socket copy, protocol stacks). A large kernel share with a small managed share means the fix is I/O shape — fewer and larger writes, less copying — not another micro-optimization in C#. A large runtime share usually means TLS, GC or thread-pool configuration, which is out of scope for product code. Only a TWP-owned frame with meaningful inclusive time and its own self time is a code-change candidate.

Cross-check with `dotnet-counters` before concluding:

```powershell
dotnet-counters monitor -p <proxy PID> --counters System.Runtime
```

A queue length pinned at zero alongside saturated CPU rules out thread-pool starvation; a flat gen2 heap rules out GC. If the counters say the process is waiting rather than working, go back to Technique 2 — a CPU profile of a waiting process is mostly noise.

## Guardrails while optimizing

- **Real proxy improvements only — do not game the harness.** The peers are the *yardstick*, not the product. Land changes that reduce real work on the hot path for general reverse-proxy / keep-alive traffic: fewer allocations, fewer syscalls, less protocol waste, less interception tax when unused. Do **not** land knobs, special cases, or architecture copies whose only purpose is to inflate TWP÷peer on the tiny-GET probe. Use the probe to find where time burns; revert experiments that do not help the proxy itself even if a noisy pair looks green.
- **Full unit + integration suites after every change.** Performance changes are where protocol regressions hide: scheme mismatches, DATA frames racing handler dispatch, HTTP-version and Content-Length bugs on the bridges. The suites and the benchmark's own error-rate SLO catch them the same day; a green ramp with 0% errors is not a substitute.
- **A standalone external repro** (`tools/H2ExternalRepro`) validates against real internet sites, which surface flow-control and settings behavior that loopback benchmarks never exercise.
- **Wiki numbers carry their run IDs** and an explanation of *why* each number moved, so a future regression has a baseline with provenance.
- **A cool flat result is often under-powered evidence** (1–2 pairs on an 8-thread box). Prefer bytes/op or gen0 for allocation trims; require ≥5 alternating pairs, or matched Windows+Linux GHA, for ±3% RPS claims. Tag each experiment as **CI-proven** (GHA miss / regression) versus **local-only** (cool flat within noise).
- **A recorded regression is a data point, not a prohibition.** Past reverts were measured against older code, other bottlenecks and sometimes a noisy or under-powered harness. They do not forbid a retry; they tell you what to measure first and what failure to expect. Retry only with a stated reason the old cause no longer applies, a fresh paired baseline on the current tip, and the same unit/integration/GHA gates as any other change.

## Checklist

1. Re-baseline with paired same-thermal A/B before believing any gap.
2. Sweep concurrency — let the curve's shape choose the tool (serialization → dumps; per-request cost → CPU sampling).
3. `dumpasync` for where requests *wait*; `dotnet-trace` / `perf` for where cycles *burn*.
4. Decompose internal vs client-observed latency (`TWP_RPS_STAGE_TIMING`); a large gap means queueing upstream of the pipeline.
5. Read the faster system's source to answer **named** hypotheses; keep TWP's architecture.
6. Before keeping a change: confirm it is a real proxy improvement (less work / allocation / I/O on a general hot path), not a probe-only tweak to beat the peer.
7. For memory: use the harness `proxy_rss_peak_bytes` / descendant-tree sampler; confirm retention with `dotnet-gcdump` when bags or sessions look sticky; never shrink protocol windows or force a single connection to move RSS.
8. Run the full test suites and the external repro before publishing; record run IDs in the wiki.
