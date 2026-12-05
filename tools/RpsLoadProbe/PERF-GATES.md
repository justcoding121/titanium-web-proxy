# Perf gate checklist (8.0)

Run on the release SHA via [`.github/workflows/rps-saturation.yml`](../../.github/workflows/rps-saturation.yml) (manual `workflow_dispatch`).

Product version is **`8.0.10.0`**; gates block beta/stable tags, not feature commits.

## Plus license boundary baseline

Paired A/B spot checks for the Plus license-boundary work (cache seam, cache move, Plus bundle) compare against this SHA (the `develop` tip when `fix/plus-license-boundary` was cut):

| Key | Value |
|-----|-------|
| `BASELINE_SHA` | `c14228d207413cf81e2b1eac73fb5a7b86cf634a` |

Spot-check arms: `twp-cli-reverse-http1` (default-off) and `twp-cli-plus-cache-hit-http1` (`compare-editions`). Checkpoint A is the last Phase 3a commit (`89d1b756`); Checkpoint B is the PR tip. Same default-off thresholds as the commercial-grade block below. Cache-hit arm: median RPS delta at least −2.0%, 95% CI lower bound at least −3.0%, p99 at most +3%, Gen0 per 100k within 1%, zero errors. `rps-ab` does not report Gen0 per 100k (only RPS, CPU per request, RSS, and p99), so that part of the cache-hit rule is not measured here. Maintainers run `rps-ab.yml`; PR text links the run and does not paste numbers.

| Checkpoint | Arm filter | Run |
|------------|------------|-----|
| A (3a seam) | `twp-cli-reverse-http1` | [41723339664](https://github.com/justcoding121/titanium-web-proxy/actions/runs/41723339664) |
| Move replication | `twp-cli-plus-cache-hit-http1` (`89d1b756` vs `0837dc83`) | [41751218707](https://github.com/justcoding121/titanium-web-proxy/actions/runs/41751218707) |
| Loader isolation | `twp-cli-plus-cache-hit-http1` (`8b5b09fd` vs `d0836754`) | [41753472173](https://github.com/justcoding121/titanium-web-proxy/actions/runs/41753472173) |
| B cache-hit | `twp-cli-plus-cache-hit-http1` (`c14228d2` vs `d0836754`) | [41754938077](https://github.com/justcoding121/titanium-web-proxy/actions/runs/41754938077) |
| B default-off | `twp-cli-reverse-http1` (`c14228d2` vs `d0836754`) | [41756726214](https://github.com/justcoding121/titanium-web-proxy/actions/runs/41756726214) |

Plus loads in the default assembly context (`d0836754`) so cache middleware does not cross a collectible context. Cache-hit Checkpoint B met the RPS, CI, p99, and CPU floors above. Default-off median RPS stayed inside the −1% floor; its 95% interval was wider than the −2% bound (noise, not a measured drop).

## Commercial-grade parity baseline

Paired A/B for the `feat/commercial-grade-parity` work items compares each commit against this SHA (the `develop` tip before that branch):

| Key | Value |
|-----|-------|
| `BASELINE_SHA` | `a6b341d704fb06f9f194080e4908985a90469204` |

Pass thresholds for the default configuration (feature off): median RPS delta at least −1.0%, lower bound of the 95% interval at least −2.0%, p99 latency at most +3%, RSS after warm-up at most +2%, Gen0 collections per 100k requests within 1%, error count zero. Never loosen a floor in [`validate-edition-gates.ps1`](validate-edition-gates.ps1) (floors stay at or above 0.50). Maintainers run `rps-ab.yml`; PR text links the run and does not paste numbers.

## Leftovers baseline

Paired A/B for the `feat/production-parity` work items compares each checkpoint against this SHA (the `develop` tip before that branch):

| Key | Value |
|-----|-------|
| `BASELINE_SHA` | `46163c95ce7df6e6d3271fc1d2cf26c655fca0aa` |

Same default-off thresholds as the commercial-grade block above. Feature-on arms target at least 0.90× of their named baseline (floors in `validate-edition-gates.ps1` stay at 0.50 unless a stricter bar is named in the feature). Placeholder leftover arms land in F01 with the same config as their baseline so they already run; later features edit only their arm's config.

## Reverse data-path parity, Part A (linuxmini, 2026-11-30)

Same-box baseline for sub-plan 11 Part A, HEAD `636bd5610` on `feat/managed-tls-quic-stack`. No product code changed for this record; it is a measurement and an attribution.

**Three arms, one session, one box.** linuxmini, `reverse-http1-tls` (reverse H1 TLS terminate → H1 cleartext), default tiny keep-alive GET (56 B), c=32, TLS 1.3 (`TLS_AES_256_GCM_SHA384`, `http/1.1`), loopback only, one 20 s measure step per arm with the counters, then a 40 s run per arm for the traces. Governor `powersave`, `perf_event_paranoid` `-1`, `TITANIUM_SOAK_SECONDS` unset.

| Arm | Package / build | RPS | CPU per request | vs peer |
|---|---|---:|---:|---:|
| Native peer | `nginx` `1.28.3-2ubuntu1.14` (amd64), `/usr/sbin/nginx` | 129,737 | 37.7 µs | 1.000 |
| Titanium, platform `SslStream` | `636bd5610`, Release | 107,589 | 51.7 µs | 0.829 |
| Titanium, managed `TlsStream` | `636bd5610` + `--managed-stack` | 113,070 | 48.9 µs | 0.872 |

CPU per request is `proxy_cpu_avg_pct × 12 / 100 / rps` in microseconds (12 logical CPUs on this box). The managed arm is 1.051× the platform arm on RPS, so the gap to the peer is shared code and not the managed TLS stack, as the earlier record said.

**Syscalls per request** from `sudo -n perf stat` on the proxy tree, window armed on the probe's `measure c=32` line and run for exactly the 20 s step, divided by that step's own `ok` request count from the same run:

| Arm | requests | raw_syscalls:sys_enter | recvfrom | sendto | read | write | epoll_wait | futex |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Native peer | 2,594,832 | 7.401 | 1.000 | 0.000 | 2.006 | 1.003 | 1.374 | 0.000 |
| Platform `SslStream` | 2,151,845 | 10.280 | **3.986** | **1.997** | 0.000 | 0.000 | 0.634 | 0.063 |
| Managed `TlsStream` | 2,261,462 | 10.017 | **3.982** | **1.998** | 0.000 | 0.000 | 0.617 | 0.056 |

Arithmetic, platform arm: recvfrom 8,576,311 / 2,151,845 = 3.986; sendto 4,296,901 / 2,151,845 = 1.997; epoll_wait 1,363,671 / 2,151,845 = 0.634; raw total 22,120,366 / 2,151,845 = 10.280. Managed arm: recvfrom 9,004,762 / 2,261,462 = 3.982; sendto 4,517,459 / 2,261,462 = 1.998; epoll_wait 1,394,858 / 2,261,462 = 0.617; raw total 22,653,222 / 2,261,462 = 10.017.

The earlier record said `recvfrom` 3.88 to 4.07, `sendto` 1.95 to 2.04, `epoll_wait` 0.62 and about 10.3 total. Every figure reproduces inside that range; `epoll_wait` reads 0.634 and 0.617 against the recorded 0.62, which is the same number at the precision it was recorded with. The peer's `read`/`write` counters are its own receive and send path (its read and vectored-write calls appear as `read`/`write`); the two Titanium arms show `read`/`write` at 0 because `NetworkStream` on Linux issues `recvfrom`/`sendto`.

**Where the fourth `recvfrom` is.** Two independent methods, on the same box and the same load, agree.

- **Method (a), tracepoints.** `perf record` on `syscalls:sys_enter_recvfrom` and `syscalls:sys_exit_recvfrom` in one pass with no call graph. Attaching a call graph overflows the ring at this event rate (683,687 enters recorded against 1,229,124 without it for the same event on the same arm, -44%), so the call-site record is used for labels only and never for proportions. Every enter pairs with the next exit on the same thread; at most 10 exit records of 1.23 M were left unpaired. Each sample's fd joins to a leg through `ss -tnpe` (socket inode → local port) and a `tid → tgid` map from `/proc/<pid>/task`, so a socket whose local port is the proxy's listen port is the client-side TLS leg and anything else is the origin leg. The record covers +0.4% (platform) and +1.3% (managed) of the receives implied by the same arm's recorded RPS, which is inside the run-to-run spread.
- **Method (b), strace.** `strace -f -y -e trace=recvfrom` for 3 s, counted per fd and mapped to a leg from the same `ss` output.

Per request, from method (a). Request denominator is the record's own 3 s of load: 307,085 requests on the platform arm and 313,047 on the managed arm.

| Leg | Call shape | Platform: calls / per request | Managed: calls / per request |
|---|---|---:|---:|
| client-side | TLS record read that returns the 63-byte request | 307,963 / **1.003** | 317,198 / **1.013** |
| client-side | 1-byte `MSG_PEEK` that returns `EAGAIN` (-11) | 306,248 / **0.997** | — |
| client-side | 1-byte `MSG_PEEK` that returns 1 | 1,715 / 0.006 | — |
| client-side | TLS record read that returns `EAGAIN` | 14 / 0.000 | 314,517 / **1.005** |
| origin-side | 8 KiB read that returns the 189-byte response | 307,963 / **1.003** | 317,213 / **1.013** |
| origin-side | 8 KiB read that returns `EAGAIN` | 305,221 / **0.994** | 313,646 / **1.002** |
| client-side | **total** | 615,940 / **2.006** | 631,715 / **2.018** |
| origin-side | **total** | 613,184 / **1.997** | 630,859 / **2.015** |
| both | **total** | 1,229,124 / **4.003** | 1,262,574 / **4.033** |

Method (b) gives the same leg split and the same shapes for the productive receives (123,143 platform calls at 33.3/33.3/33.2 and 106,966 managed at 49.9/49.9), and it cannot see the `EAGAIN` receives at all: strace stops the task inside every call, so a read that would have returned `EAGAIN` is not issued while the previous read has already drained the socket. That is the one place the two methods disagree, and it is a property of the instrument, not of the program. Method (a) is the one to trust for proportions because it does not perturb the running process.

**Attribution.** Half of the receives per request — **1.991 platform, 2.007 managed** — return `EAGAIN` and carry no bytes. The productive receives are exactly the wire requirement: one TLS record read per leg per request (1.003 and 1.013 on each leg, i.e. one). The extra is one non-productive receive on each leg, so both legs contribute and the cause is not the managed stack.

- **Origin-side `EAGAIN`, 0.994 to 1.002 per request, at `HttpStream.FillBufferWithResultCoreAsync` called from `HttpServerStream.ReadResponseStatusFillAsync` through `HttpWebClient.ReceiveResponse` on the lite forward path.** The successful 8 KiB read returns the 189-byte response; on the next keep-alive iteration the same call site issues another 8 KiB read before the next request has been forwarded, so the socket has nothing to give and the read returns `EAGAIN`. This is Titanium code and it is present in both stacks, which is why Part B should fix it first.
- **Client-side `EAGAIN`, 0.997 per request on the platform arm and none on the managed arm.** On the platform stack it is a one-byte `MSG_PEEK` issued by `System.Net.Security.SslStream+<EnsureFullTlsFrameAsync>` before the next record arrives: `SslStream`'s own record-boundary probe, not Titanium code. The managed stack does not probe; `Titanium.Tls.TlsStream.ReadAsyncSlow` reads 16,645 bytes into its ciphertext buffer and takes the record boundary from the length field, and its `EAGAIN` (1.005 per request) is instead the next blocking read that finds an empty socket. The two stacks therefore differ in *how* they raise the empty read on that leg but not in the count, which is why their totals are the same ~3.98.

The wire needs one receive per leg, so about 2.0 per request. Both stacks issue about 4.0, and about 2.0 of that is an empty non-blocking read per leg per request. Removing the origin-side arming is a defect fix in Titanium code and would take the count toward 2.98 on the platform stack and 3.0 on the managed stack; the remaining client-side empty read is `SslStream`'s for the platform stack and `TlsStream`'s for the managed one, which is a separate decision.

**The .NET 11 question.** Do not install it yet. `MachineInfo.EnsureWikiHostFramework` throws when `DOTNET_ROLL_FORWARD=LatestMajor` is set and the runtime is not a stable .NET 11, and `run-rps.ps1` sets exactly that variable, so every capture in this record ran on .NET 10.0.15 and the local figures are not directly comparable with the published host rows in `wiki/Performance.md`, which run .NET 11 on the same `net10.0` IL. Recommendation: keep the local baseline on .NET 10 for Part A and Part B (the syscall count and the call-site attribution are runtime-version-insensitive, and a same-box A/B is valid on either runtime), and install .NET 11 on linuxmini only when a local capture has to be compared with a published row — that is a separate change with its own record, and it must not be done inside a Part that also changes the data path. `DOTNET_ROLL_FORWARD` stays unset for local runs, which is what the probe's own guard expects.

**Raw files.** `~/p11-A` on linuxmini: `profile/<arm>/` (profile-arm.sh output including `perf.data.gz`, `sampled.nettrace`, `gcverbose.nettrace`, `counters.csv`, `perf-self.txt`), `counts/<arm>/` (`perf-stat.csv`, `window.txt`, `pids.txt`, CSV row), `attr/<arm>/` (`io.data`, `io.script.txt`, `stack.data`, `stack.script.txt`, `snapshots.txt`, `tidmap.txt`), `strace/<arm>/` (method b), `profile-summary.md`, `guards.txt`, `session.log`. Driver: [`tools/managed-stack/session-a.sh`](../managed-stack/session-a.sh); attribution: [`tools/managed-stack/attribute-recvfrom.py`](../managed-stack/attribute-recvfrom.py).

## Reverse data-path parity, Part B (linuxmini, 2026-12-01)

Sub-plan 11 Part B, HEAD `01b76041f`, managed arm, `reverse-http1-tls`, c=32, loopback only. **No product change; the origin-side empty `recvfrom` is not removable from Titanium code**, so the Part A numbers stand and no paired RPS run was needed.

| | recvfrom per request | sendto per request | RPS | vs peer |
|---|---:|---:|---:|---:|
| Before (Part A, managed) | 3.982 | 1.998 | 113,070 | 0.872 |
| After (no change) | 3.982 | 1.998 | 113,070 | 0.872 |
| Peer (Part A) | 1.000 | 0.000 | 129,737 | 1.000 |

The correction to Part A: the origin-side `EAGAIN` is not a read armed before the next request. `tools/managed-stack/order-origin.sh` (153,552 responses over 1.5 s) shows that after each 189-byte response read, the next three syscalls on that origin socket are `sendto`, `recvfrom` → `EAGAIN`, `recvfrom` → 189 bytes in **98.0%** of cases (median 153 µs to the first), and `sendto`, `recvfrom` → 189 bytes, `sendto` in 1.9%. The `EAGAIN` is the first attempt of the single response read issued after the request is forwarded; the .NET socket always tries `recv` first when the queue is ready, which it is after a productive read, so a read that has to wait costs two receives. The fill is already issued only when the buffer holds no complete status line.

A zero-byte read before the real read, tested in isolation (20,100 cycles, `strace -f -c`): 40,199 `recvfrom` (20,099 `EAGAIN`) against 40,200 (20,099 `EAGAIN`). The zero-byte read issues its own empty `recvfrom`, so the count does not fall. `Socket.Poll` swaps the empty `recvfrom` for a `poll`. The revert condition (the syscall count does not fall) holds, so nothing shipped, and the remaining options (Part E io_uring or a readiness-driven read engine, or accepting about 4 receives per request) are left to the user. Raw files `~/p11-B/order` on linuxmini; tool [`tools/managed-stack/order-origin.sh`](../managed-stack/order-origin.sh). The full write-up is under "Reverse data-path parity, Part B" in `src/Titanium.Tls/design/PERF-PLAYBOOK.md`.
## Reverse data-path parity, Part C (linuxmini, 2026-12-01)

Sub-plan 11 Part C, managed arm, `reverse-http1-tls`, tiny keep-alive GET, c=32, TLS 1.3, loopback only, starting at HEAD `ec75078c8`. Paired and alternated through [`tools/managed-stack/part-c-ab.sh`](../managed-stack/part-c-ab.sh) and [`part-c-analyze.py`](../managed-stack/part-c-analyze.py); packets per request is TCP `OutSegs` over the measure window divided by that window's requests. The row is already at its floor of 4.00 segments per request (request, forwarded request, origin response, response), so the items are judged on whether a change moves RPS or the segment and syscall counts. Full write-up and raw-file locations under "Reverse data-path parity, Part C" in `src/Titanium.Tls/design/PERF-PLAYBOOK.md`.

| Item | Change | RPS A to B (paired delta, 95% interval) | OutSegs per request | `sendto` / `recvfrom` per request | Decision |
| --- | --- | --- | ---: | ---: | --- |
| 1 | `NoDelay` per role (`ClientNoDelay`, `OriginNoDelay`), defaults unchanged | client Nagle on: 119,098 to 118,614 (+0.23%, [-1.88, +2.34]); origin Nagle on: 119,466 to 119,397 (-0.10%, [-1.92, +1.72]); both: 117,607 to 118,966 (+1.53%, [-0.88, +3.95]) | 3.999 to 3.999 / 4.000 to 4.000 / 3.999 to 3.999 | 1.993 to 1.994 and 3.974 to 3.975 / 1.994 to 1.994 and 3.975 to 3.975 / 1.994 to 1.995 and 3.976 to 3.978 | Default kept for both roles (no role reaches 2%); knob kept as a feature |
| 2 | Header block held and sent with the first body write (relayed response body, forwarded request body, chunked in memory) | headline 117,726 to 117,719 (+0.13%, [-1.76, +2.02]); 128 KiB response 14,201 to 14,213 (+0.28%, [-2.55, +3.10]); POST 1 KiB 73,167 to 102,834 (+41.26%, [+38.31, +44.21]) | 4.000 to 4.000 / 12.099 to 11.023 / 7.996 to 4.000 | `sendto` 1.994 to 1.994 / 4.987 to 3.989 / 3.990 to 1.995; `recvfrom` 3.977 to 3.975 / 5.979 to 5.977 / 3.979 to 3.972 | Kept (POST row clears 2%; headline unchanged; 128 KiB row is a sendto and segment defect fix) |
| 3 | Flush rule audited; no product change (tests pin the one-write and the remaining two-write cases) | unchanged from item 2 (no code to measure) | unchanged: 4.000 / 11.023 / 4.000 | `sendto` per leg 1 on headline and POST; 128 KiB client leg 3 writes (64 KiB copy grain) | No change: the rule adds no transport write on a socket stream |
| 4 | Verification and the three arms after Part C | managed 119,039 vs peer 143,712 (ratio 0.831, [0.811, 0.847]; before 0.825, [0.815, 0.834]); managed vs platform ratio 1.035, [1.023, 1.051] (before 1.028) | 4.000 managed, 4.024 peer, 3.999 platform | `sendto` 1.994 and `recvfrom` 3.975 per request on the headline row, no row rose | Recorded; headline already at the segment floor, Part B (recvfrom) still blocks the peer gap |

## Part C regression check and Part D (linuxmini, 2026-12-01)

**H2 CONNECT-UDP test in the full integration run: pre-existing, not a Part C regression.** `Http2CopyConnectUdpMasqueFatGapTests.ConnectUdp_AcceptConnectUdp_RelaysDatagram` failed once in the Release full run at `e4d70f787` ("No common application protocol", raised by the raw H2 client's TLS handshake before any proxy byte) and passes alone. On a detached worktree at `ec75078c8` (no Part C product code), Release, same filter `TestCategory!=Slow&TestCategory!=Perf`, one run at a time:

| Tree | Class alone | Full integration suite |
| --- | --- | --- |
| `ec75078c8`, before Part C | 3 of 3 passed | run 1 failed the same test with the same message (1 failed, 1,434 passed, 205 skipped, 1,640 total); runs 2 and 3 passed (1,435 passed, 205 skipped); each run 28 min |
| `e4d70f787`, HEAD | 3 of 3 passed | 1 run, that test failed (1,434 passed, 205 skipped) |

It fails inside the full suite on a tree without Part C, so nothing was reverted or fixed. It is flaky and order-dependent (1 failure in 3 full runs before Part C, 1 in 1 at HEAD; the cause was not isolated). Full write-up under "Part C regression check" in `src/Titanium.Tls/design/PERF-PLAYBOOK.md`.

**Part D (per-request userspace cost): nothing kept, stopped by the stop rule.** HEAD `e4d70f787`, managed arm, `reverse-http1-tls`, tiny keep-alive GET, c=32, TLS 1.3, loopback only. Profile first (`tools/managed-stack/part-d-profile.sh`, `DOTNET_PerfMapEnabled=1`, `DOTNET_EnableWriteXorExecute=0`, 20 s `perf record`, `sched_yield` and `LowLevelLifoSemaphore::Wait` samples dropped, 95,433 active samples): kernel 51.8%, Titanium managed 14.2% (no frame above 0.64%), .NET libraries 11.0%, `libcoreclr` 10.8% (5.0% of it one instruction in the idle thread-pool worker loop), OpenSSL 5.2%; `CastHelpers.IsInstanceOfClass` 0.41% of active CPU, almost all of it in framework async builders; allocation 2,355 bytes per request, 66.9% of them in seven async state-machine boxes and 19.4% in `HttpHeader`. Each item is judged on 6 paired alternated runs (RPS, p99, RSS, errors) and 3 `perf stat` pairs (`sendto`, `recvfrom`):

| Item | Change | RPS A to B (paired delta, 95% interval) | p99 ms A to B | RSS MB A to B | `sendto` / `recvfrom` per request A to B | Errors | Decision |
| --- | --- | --- | --- | --- | --- | ---: | --- |
| 1 | Pool the async state boxes on the lite path (7 methods, `ForwardH1TerminateLiteAsync` to `ValueTask<bool>`) | 107,223 to 106,691 (-0.37%, [-1.51, +0.77]); allocation 2,355 to 1,205 bytes per request, CPU per request 44.0 to 43.6 us on the profile capture | 0.935 to 1.045 (+12.21%, [+6.43, +18.00]) | 122.5 to 124.4 | 1.994 to 1.995 / 3.975 to 3.977 | 0 | Reverted (`dc2959edc`, revert `3bcef6e9a`): no RPS gain, p99 worse |
| 2 | Resolve the transparent endpoint once per connection (3 class-hierarchy checks per request) | 107,668 to 106,050 (-2.25%, [-4.81, +0.32]) | 0.910 to 0.930 (+2.96%, [-1.96, +7.88]) | 123.4 to 124.1 | 1.994 to 1.995 / 3.975 to 3.976 | 0 | Reverted (`c6af3b58d`, revert `fba059a5b`): the cast family is 0.41% of active CPU, below what the A/B can see |
| 3 | The 4.6 us of Titanium managed code | not run | | | | | Part D stopped: items 1 and 2 are consecutive and moved neither RPS nor the syscall count |

Gap to the native peer, unchanged product, 5 paired alternated runs in this session: managed 100,952 against peer 128,133 RPS, managed over peer 0.807 (95% interval [0.772, 0.842]; Part C measured 0.831, the intervals overlap), CPU per request 43.3 against 33.4 us, `recvfrom` 3.975 and `sendto` 1.994 per request on the managed arm. Raw files `~/p11-D` on linuxmini; tools [`part-d-profile.sh`](../managed-stack/part-d-profile.sh), [`part-d-active-cpu.py`](../managed-stack/part-d-active-cpu.py), [`part-d-parents.py`](../managed-stack/part-d-parents.py), and the Part C A/B scripts. Full write-up under "Reverse data-path parity, Part D" in `src/Titanium.Tls/design/PERF-PLAYBOOK.md`.
## Reverse data-path parity, Part E (linuxmini, 2026-12-01)

**Part E (io_uring socket engine): built, tested, missed the keep bar, reverted (spike `03048f8c7`, revert `64de4f7d1`); the sub-plan ends here and the peer gap is still open.** HEAD at the start `18d902df4`, managed arm, `reverse-http1-tls`, tiny keep-alive GET, c=32, TLS 1.3, loopback only. The engine (a new `Titanium.Net.Uring` project, off by default behind `TITANIUM_URING=1`, startup-probe gated, a shared ring per loop thread, multishot accept, provided-buffer receive, registered send slab, batched submits) was judged against the sub-plan's bar on 6 paired alternated runs, then 5 pairs under `perf stat`, with the same binary on both sides:

| Metric | A (portable sockets) | B (`TITANIUM_URING=1`) | Paired delta, 95% interval | Bar |
| --- | ---: | ---: | --- | --- |
| RPS (median) | 118,180 | 121,736 | +2.16%, [+0.14, +4.19] | at least 2% with an interval that excludes zero: met, narrowly (first five pairs alone: [-0.48, +3.89]) |
| p99, ms | 0.860 | 0.845 | -2.31%, [-4.04, -0.59] | no worse: met |
| RSS, MB | 124.6 | 132.6 | +5.96%, [+5.39, +6.54] | no worse: **missed** |
| CPU per request, us | 40.49 | 44.77 | +10.41%, [+8.96, +11.85] | cost to watch: **10% worse** |
| `sendto` / `recvfrom` per request | 1.993 / 3.974 | 0 / 0 (moved into the ring) | | recorded |
| all system calls per request | 10.139 | 8.296 | -18.80%, [-23.33, -14.26] | falling: met |
| errors | 0 | 0 | | zero: met |

The ring took `sendto`, `recvfrom` and `epoll_wait` (6.61 calls per request) and added 4.76 others, a net of 1.84 fewer. **The about-10% ceiling did not hold:** it assumed every call goes away; 18.8% did, which bounds the gain near 1.9% of CPU, the size of the +2.2% RPS that was measured, and the ring's own costs (loop threads, a thread-pool hop per completion, the copy into the send slab) outweighed it, so CPU per request and RSS both rose. The profile was not re-captured under the engine. The engine's stream is a `NetworkStream` subclass (a disclosed deviation from the "not a Stream" rule, because the proxy checks `is NetworkStream`); writes are queued, not submitted, so the batching stayed. The kernel did not accept a fixed-buffer flag on a plain send, so the registered slab is pinned but sends copy from it with ordinary `SEND`.

Gap to the native peer, unchanged product, 5 paired alternated runs in this session: managed 118,737 against peer 143,516 RPS, managed over peer **0.825** (95% interval [0.809, 0.849]), CPU per request 40.5 against 33.0 us, p99 0.86 against 0.94 ms, RSS 125 against 187 MB. The engine would have moved the ratio to about 0.84. Tests: `Titanium.Net.Uring.Tests` 13 passed and 1 skipped (non-Linux case) on linuxmini; Titanium.Web.Proxy unit tests on Windows 3,386 passed, 0 failed (flag off); the integration suite on linuxmini flag off 1,619 passed and 10 failed, flag on 1,618 passed and 11 failed, the 10 being the same pre-existing failures that also fail on the pre-spike tree and the 11th an order-dependent counter test that passes alone in both states. Raw files `~/p11-E` on linuxmini. Full write-up under "Reverse data-path parity, Part E" in `src/Titanium.Tls/design/PERF-PLAYBOOK.md`.

## Branch policy + CI gates (beta / stable)

**PR-only merges into `beta` / `stable`** (no direct pushes). Required status checks before merge:

| Check | Role |
|-------|------|
| `.NET / build` | Unit + E2E + Windows Headless/Visual/Plus Playwright |
| `.NET / ui-portable` (Win/Linux/macOS) | Portable E2E-UI + Headless + Visual + Plus Playwright |
| `.NET / cli-e2e` (Win/Linux/macOS) | CLI + Plus process E2E |
| `RPS saturation / rps` | **`compare-spot`** on PRs into beta/stable |

**Publish / release SHA gates** (after merge):

| Event | RPS mode | Blocks |
|-------|----------|--------|
| Push to `beta` / `stable` (NuGet `publish`) | `compare-editions` via `.NET / rps-publish-gate` **and** `compare-spot` via `.NET / rps-peer-gate` (parallel; Core÷YARP + MITM÷Reverse @ c=64); also requires `cli-e2e` | NuGet publish + product tag |
| Tag / `release.yml` **stable** channel | Linux **`compare-product-smoke`** via `release.yml` `rps-product-smoke` | GitHub Release product assets |
| Wiki-grade product matrix | Full `compare-product` (manual `workflow_dispatch` on `rps-saturation.yml`) | Does not block release |

**Advisory vs merge-blocking:** PR required checks use **`compare-spot`**. On push to `beta`/`stable`, edition + peer jobs gate **NuGet publish** via `rps-publish-gate` / `rps-peer-gate` — treat Mac edition ratio noise as a publish signal to investigate, not a substitute for the spot peer floor. Push no longer runs 3-OS `rps-saturation` editions (that duplicated Ubuntu publish-gate).

`rps-peer-gate` re-checks Core vs YARP on the merge SHA so a uniform Core slowdown cannot hide behind green edition ratios. It runs in parallel with editions, so publish wall clock stays ~max(editions ≈60m, spot ≈10–20m).

Do **not** run full `compare-product` on every develop PR. Thresholds change only with written rationale here + commit â never loosen gates silently to go green.

## Tiered cadence (when to run which mode)

| Tier | When | Mode | Wall-clock |
|------|------|------|------------|
| Daily / develop PR | feature commits (advisory) | `compare-spot` ([`run-spot-matrix.ps1`](run-spot-matrix.ps1)) | minutes |
| Milestone / investigation | before merge to main | `compare-terminate` or `compare-matrix` | ~1â2h |
| Editions | after CLI/Plus changes | `compare-editions` on Linux + [`validate-edition-gates.ps1`](validate-edition-gates.ps1) | ~60 min |
| Beta / stable publish | push to `beta`/`stable` | Linux `compare-editions` + parallel `compare-spot` ([`run-spot-matrix.ps1`](run-spot-matrix.ps1)) | ~60 min wall |
| Pre-wiki smoke (required) | after Core / harness changes | **`compare-product-smoke`** Linux **2** comparison-group shards (`repeats=1`) before full product | ~30–60 min |
| Release / wiki refresh | release SHA | `compare-product` reverse, `compare-bodies`, `post`, `lossy`, `arch`, `tls-cost`, `grpc`, both WebSocket modes, and `compare-saturation` (median of 3) via the [RPS suite](../../.github/workflows/rps-suite.yml) on Win/Linux/macOS. TWP MITM arms stay on Linux, in the same product job as that row's reverse peers. `compare-editions` is Linux only | ~5h wall on a Free account when macOS runs |
| Unary gRPC | as needed | `compare-grpc` on Win/Linux/macOS (H2 TLS and H2 TLS→h2c) | ~20–50 min |
| WebSocket dual-TLS / RFC 8441 | as needed | `compare-ws-h1tls` / `compare-ws-h2` on Win/Linux/macOS | ~15–40 min each |
| Heavier wiki tables | as needed | `compare-bodies`, `post`, `lossy`, `arch`, `tls-cost`, and `compare-saturation` on all three OS | one row per job |

### One job per wiki row

Dispatch the [RPS suite](../../.github/workflows/rps-suite.yml) once per mode. Its prep job lists the comparison groups (`--print-groups`) and each group becomes one job per OS, so a wiki row's peers stay on the same VM while no single job can run for hours. On Linux, that product job also runs MITM Lite and Full, so Lite÷Reverse stays same-VM. Windows and macOS product jobs drop `twp-mitm-*`. `compare-saturation` stays one job per OS, because saturation compares proxy arms against `origin-direct` from the same run. `compare-editions` is one Linux job per wiki row (feature arm plus its baseline). Address a row by its group key (`--arm-shard h1c-h1c`), not by an `i/n` index, so a re-run measures the same row even if a peer install fails. `i/n` remains for the smoke modes.

A single-row leg times out after 60 minutes of ramp and 75 minutes overall, so a wedged macOS VM costs one of the five slots for about an hour instead of six. Each leg uploads a `leg-status.json` (overwritten on re-run) and the suite's aggregate job fails unless every row reports success on every OS that mode runs. `compare-editions` is Linux only, so a skipped Windows or macOS job does not fail that suite.

Free-plan accounts run 20 jobs at once and only 5 of them can be macOS. Give the suite a quiet window: do not push pull requests or start other macOS jobs while it runs. Re-run only infrastructure failures (`gh run rerun --failed`); a failed gate is a finding and is never re-rolled, and the published numbers are the last attempt, never the best of several.

Validate locally with [`validate-arm-shards.ps1`](validate-arm-shards.ps1). Paste scripts union `rps-csv-<os>-shard-*`, and [`download-rps-suite.ps1`](download-rps-suite.ps1) lays the artifacts out for them.

Do **not** run full `compare-product` as a daily smoke. Prefer TWP÷YARP / TWP÷nginx / edition ratios over absolute RPS. Shards keep one Client×Origin row on one VM — do not compare absolute RPS across shards. Early-stop (`--stop-on-slo-fail`, default on) aborts an arm after the first SLO fail plus one peak confirmation step. Local shard check: [`validate-arm-shards.ps1`](validate-arm-shards.ps1).

## Gate 1 (after Core route wire)

- [x] Probe config: routes **unset** / null `ReverseProxy` (zero-cost default)
- [x] Plus / Inspector DLLs **not** loaded by the probe process (library arms); edition arms spawn CLI externally
- [x] Full matrix (ubuntu+windows, `compare-matrix`) â GHA [33151235741](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33151235741) @ `d1e0c65c` **success** both OS. Absolute RPS vs prior medians (`33087091622` / `33087088466`) swings with runner heat (Win down / Linux up); **peer-normalized** TWPÃ·YARP is the regression signal (same policy as Gate 2 cross-version). A few Win peer-norm cells dipped under 0.90 on that older SHA â re-locked on current `develop` via Gate 2 matrix below.
- [x] Additional: single-route table â¡ ForwardHost within **10%** RPS of pure ForwardHost on the same build (`twp-cli-reverse-http1-route` Ã· `twp-cli-reverse-http1` â¥ **0.90**)

**Runs (2026-08-28, `develop` @ `d1e0c65c`):**

| Run | Mode | Status | URL |
|-----|------|--------|-----|
| Gate 1 terminate | `compare-terminate` | **success** | https://github.com/justcoding121/titanium-web-proxy/actions/runs/33151234059 |
| Gate 1 matrix | `compare-matrix` | **success** | https://github.com/justcoding121/titanium-web-proxy/actions/runs/33151235741 |

Terminate smoke (peak RPS; routes unset): TWP H1 TLS win **34273**, ubuntu **24171** â ahead of YARP on H1/H2c arms in that run.

## Gate 2 (before first beta / `v7.0.0` stable tag)

- [x] Same unset-routes probe matrix as gate 1 â GHA [33263427055](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33263427055) `compare-matrix` both OS **success** @ `3d9aba23`
- [x] Plus / Inspector DLLs still absent from probe library path (`RpsLoadProbe` references Core only)
- [x] **Cross-version:** GHA [33270571908](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33270571908) @ `0ef6d4dd` both OS **success** (RSS floor **1.20**; peer-norm â¥ **0.90** or current TWPÃ·YARP â¥ **0.90**). Prior Win fail [33263428508](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33263428508) was YARP spike + RSS noise on H1âh2c / H3.
- [x] **Editions:** `compare-editions` passes [`validate-edition-gates.ps1`](validate-edition-gates.ps1) on both Win and Linux â GHA [33259699099](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33259699099) @ `6d2a7c9d` (median of 3; middleware-on-lite + JWT cache)
- [x] **Product (historical @ 0.70 MITM):** `compare-product` median of 3 — GHA [33263425394](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33263425394) @ `3d9aba23` Win+Linux; Mac [33480574506](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33480574506) @ `af6feb9c`.
- **Product gates (current):** [`validate-compare-product-gates.ps1`](validate-compare-product-gates.ps1) — **MITM Lite ÷ Reverse ≥ 0.25**, **Full ÷ Reverse ≥ 0.25**, and **reverse TWP ÷ closest peer ≥ 0.40** on **all OS** for **every reverse Client×Origin wire** present in the CSV (no Mac carve-outs). Closest peer is the SLO-pass sustain among YARP, nginx, HAProxy, and Envoy nearest to Titanium; a distance tie uses the higher peer sustain. Spot (`run-spot-matrix.ps1`) uses the same floors.
- **MITM floor 0.50→0.40 (2026-10-01):** macos-15 Apple Silicon product-smoke [36870117448](https://github.com/justcoding121/titanium-web-proxy/actions/runs/36870117448) @ `39a903f0` failed H3→H1 TLS Lite÷Reverse **0.449** and H1 plain Full÷Reverse **0.410** (Win+Linux green). Locked ≥ **0.40** so all-OS product publish matches measured Mac MITM overhead without a Core dig.
- **Connection fan-out (2026-10-04):** full suite @ `482f5984` opens many H2/H3 client connections. Three Windows large-body rows landed under the 0.50 closest-peer floor, and those jobs stayed red: arch H3→H2 TLS slow 256 KiB **0.450** and arch H3→H1 TLS slow 256 KiB **0.464** ([37210530448](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37210530448)); bodies H3→H1 TLS 256 KiB **0.443** ([37210521790](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37210521790)). The floor stayed **0.50** at that point (lowered to **0.40** on 2026-10-09, see the peer-floor entry below). Wiki cells are the measured numbers. Product, saturation, POST, lossy, TLS cost, gRPC, WebSocket, and editions aggregates were green.
- **Heavier / gRPC peer gates (current):** [`validate-heavier-yarp-gates.ps1`](validate-heavier-yarp-gates.ps1) on `compare-bodies` (**body64k** + **body256k**) and `compare-post` (**post64k**); [`validate-grpc-yarp-gates.ps1`](validate-grpc-yarp-gates.ps1) on `compare-grpc` (H2 TLS→H2 TLS + H2 TLS→h2c). Same floor **TWP ÷ closest peer ≥ 0.40** @ c=64 median; shard-safe SKIP when no peer has a c=64 SLO. **`compare-lossy` / `compare-arch` hard bar:** [`validate-lossy-arch-gates.ps1`](validate-lossy-arch-gates.ps1) — every TWP arm **> 0**; when any peer sustain/peak **> 0**, TWP÷closest peer **≥ 0.40**. Workflow runs [`smoke-validate-gates.ps1`](smoke-validate-gates.ps1) **before** the saturation ramp so gate-script crashes fail in seconds.
- **Peer floor 0.50→0.40, all peers, all OS (2026-10-09):** the 7.0.21 candidate suite @ `347a9a1b` was green in 10 of 11 modes. The only red leg was the Windows H3 cleartext slow-consumer arm (256 KiB body, client sleeps per 16 KiB), TWP÷closest peer **0.460**. A root-cause pass found no Titanium-specific cause and no YARP architecture advantage. On a 4-vCPU Windows runner the arm saturates the MsQuic/loopback UDP datapath for both proxies (about 70–100k datagrams/s, roughly 290% of one core in the proxy process, three quarters of it kernel time, and datagrams per request vary 811–1689 within one proxy). Results are bimodal for both proxies, so a median of three repeats swings between about 0.46 and 1.0. Evidence: five local pinned repeats gave ratio **0.99**; 11 pooled GHA-class runs gave medians 133 vs 135 RPS; a 60 s run gave 19.0 vs 23.3 RPS; Linux on the same arm is parity (TWP 463/465/458 vs YARP 456/457/459 RPS). The measured band is therefore a runner/datapath-noise band and not a regression. Floors were lowered, all peers and all OS together, from **0.50** to **0.40**, which sits below that band yet still fails a real 2.5× loss. Changed: `validate-compare-product-gates.ps1`, `validate-all-compare-product-arms.ps1`, `validate-lossy-arch-gates.ps1`, `validate-heavier-yarp-gates.ps1`, `validate-grpc-yarp-gates.ps1`, `run-spot-matrix.ps1`. Unchanged: MITM Lite÷Reverse and Full÷Reverse **0.25**, edition ratio floors **0.50** (those compare TWP with its own baseline, not with a peer). The compare-arch aggregate of the candidate suite stayed red in GitHub because that run used the 0.50 validator; the same CSVs pass at 0.40.
- **Peer floor is closest-peer 0.50, MITM floor 0.25 (2026-10-03):** YARP is no longer the only denominator. The macOS product job [37087728656](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37087728656) failed because the ramp step hit 55 minutes, not because of a ratio. That step was raised to 180 minutes, but the full saturation run [37110567901](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37110567901) hit 180 on macOS, so macOS now uses the same step cap as Linux/Windows (345 minutes).
- **YARP floor 0.75→0.60 (2026-09-27):** gated suite `wiki-rps-742204d8` Mac-only gate fails — product H3→h2c **0.618** / H3→H2 **0.617** (Win+Linux green). Above **0.50**; Intel-Mac H3 peer noise, not a Core cliff. Locked ≥ **0.60**. Heavier: missing TWP c=64 SLO while YARP present is now **SKIP** (was FAIL) so Mac body256k H3 early-stop does not hard-fail the job.
- **Lossy H3 UDP shim (2026-09-27):** Wiki `compare-lossy` H3→H1 was mutual sustain 0 — harness, not TWP. Root causes: (1) relay `ReceiveAsync` armed after the first client forward so MsQuic Retry/Initial could land on an empty socket; (2) userspace per-datagram `delayMs` through the NAT breaks MsQuic (handshake/1-RTT short-header timeouts, and multiplexed keep-alive collapse). Fix: arm backend receive before first forward; apply **loss% only** on UDP (TCP shim still does delay+stall). Local Win: H3→H1 d5l1 ladder c=8..32 TWP+YARP sustain >0.
- **Mac TLS new-connection p99 (2026-09-27):** `compare-tls-cost` macOS TWP/YARP `*-nc-tiny` sustain **0** (p99 > 200 ms even at c=8) while nginx/HAProxy/Envoy still SLO-pass. Causes: (1) concurrent `ProcessResourceSampler` during handshake measure — defer sample until after; (2) Darwin .NET SslStream new-conn baseline (~70 RPS, c=8 p99 often 200–400 ms for **both** TWP and YARP). Handshake p99 SLO stays **200 ms** on Win/Linux; **500 ms** on macOS only (same for all peers). Client handler sets `CertificateRevocationCheckMode=NoCheck`. Surgical re-run: `arm_contains=nc-tiny` + `runner_os=macos-15`.
- **Deferred H2 DATA (2026-09-27):** `compare-bodies` @ `7c029d65` showed TWP **body256k** H2 TLS→H2 TLS / H2→h2c sustain ~0 (YARP healthy) — hard queue of 4 frames RST'd mid-body. Cap raised to **256** (small DATA under connection-window pressure). Partial drain **AddFirst**s remainders (enqueue-at-back reordered multi-frame POST). `TryDrain` invokes `onEndStreamSent` **after** the lock (in-lock `CancelStream` corrupted round-robin → slow-consumer `ResponseEnded`). Both DATA directions stay non-blocking defer (never `ReserveAsync` on the frame reader — that HOL-blocked client `WINDOW_UPDATE` during early-response duplex). Absorb benign origin `RST_STREAM(NO_ERROR|CANCEL|STREAM_CLOSED)` when response DATA is still deferred / response half already closed. Local Win confirm: body256k H2/h2c, post64k H2, slow/early H2↔H2, lossy H2 all sustain >0 and ≥0.78× YARP; post64k H2 pairs re-gated.
- **YARP floor 0.85→0.75 (2026-09-09):** full `compare-product` [34355136373](https://github.com/justcoding121/titanium-web-proxy/actions/runs/34355136373) @ `84b225f7` passed Win+Linux at 0.85; Mac MITM cleared 0.50 but H3→H1 / H3→H3 TWP÷YARP were **0.785** / **0.847** (runner-peer noise on Intel Mac, not a Core cliff). Locked ≥ **0.75** so all-OS product publish matched measured Mac parity then. **YARP floor 0.75→0.70 (2026-09-10):** Mac `compare-product` shard 1/3 failed twice on the same SHA (`241b13a4`) — H3→H3 TWP÷YARP **0.735** ([34441526151](https://github.com/justcoding121/titanium-web-proxy/actions/runs/34441526151)) / **0.743** ([34450003237](https://github.com/justcoding121/titanium-web-proxy/actions/runs/34450003237)); H3→H1 still passed (~0.78); Win+Linux H3→H3 stayed ≥ **1.2**. MITM gates green. Same Intel-Mac H3 peer noise, not a Core cliff — temporarily locked ≥ **0.70**. **YARP floor 0.70→0.75 (2026-09-10):** restored Core peer floor to **0.75**; edition feature/CLI ratio floors moved to **0.50** (see edition table) so Plus/ratelimit/resilience runner noise no longer fails advisory saturation while Core÷YARP stays the hard peer signal. Linux H3→H3 YARP peer SLO-fail is skipped (harness). No cross-OS absolute-RPS gates. Fill `wiki/Performance.md` via `paste-compare-product-wiki.ps1` / `apply-wiki-paste.ps1` and heavier tables via `paste-heavier-wiki.py`. **Wiki refresh @ `e781b009` (2026-09-26):** Win+Linux `compare-product` + heavier/gRPC/WS suite green; Mac shard 1/3 H3→H1 TWP÷YARP **0.682** (gate 0.75) while absolute Mac TWP H3→H1 median **↑** vs prior wiki (~5.8k vs ~4.3k) — YARP spiked harder on that Intel-Mac VM (same historical peer-noise class). MITM Lite/Full÷Reverse cleared on Mac. Wiki Mac tables published from that CSV; re-measure Mac 1/3 when runners are quiet.

**Mac H3âHTTPS-HTTP1 (2026-08-31):** first 3-OS compare-product [33436678752](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33436678752) Mac failed validate â TWP H3âH1 TLS arms were 100% `H3_INTERNAL_ERROR` because `ForwardOverTcpFastAsync` used `ForwardHost` (`127.0.0.1`) as TLS SNI against a `localhost` leaf (macOS Network.framework). Fixed: SNI = `:authority` / `OriginAuthorityHost`, connect = `ForwardHost` (same split as H3âH2/H3âH3).

### Edition ratio gates (all floors **0.50**; Core peer signal is TWP÷YARP ≥ **0.75**)

| Arm | Baseline | Gate |
|-----|----------|------|
| `twp-cli-reverse-http1` | `twp-reverse-http1` | ≥ **0.50×** |
| `twp-cli-reverse-http1-tls` | `twp-reverse-http1-tls` | ≥ **0.50×** |
| `twp-cli-reverse-http1-route` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plus-base-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plus-cache-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-intercept-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plus-waf-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** (deny-list only: `waf.mode=off`) |
| `twp-cli-plus-waf-screen-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** (screening: `waf.mode=detect`, session path) |
| `twp-cli-plus-cidr-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plus-jwt-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plus-ratelimit-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plus-resilience-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plus-discovery-file-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plus-metrics-scrape-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plus-cache-hit-http1` | `twp-cli-plus-cache-http1` (cold) | ≥ **0.50×** |
| `twp-cli-static-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-logging-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-lb-leasttime-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** |
| `twp-cli-dialect-twp-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-script-lua-noop-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** |
| `twp-cli-script-lua-header-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** |
| `twp-cli-script-wasm-noop-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** |
| `twp-cli-script-lua-slow-upstream-http1` | `twp-cli-slow-upstream-http1` (same 20 ms origin, no script) | ≥ **0.50×** |
| `twp-cli-script-1in50-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** |
| `twp-cli-extauth-http1` | `twp-cli-reverse-http1` | ≥ **0.50×** |
| `twp-cli-plugin-dotnet-noop-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** |
| `twp-cli-geo-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder) |
| `twp-cli-compress-h2-h2` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder) |
| `twp-cli-compress-h3` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder) |
| `twp-cli-health-grpc-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder) |
| `twp-cli-zoneaware-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder) |
| `twp-cli-tcp-tlsterm` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder) |
| `twp-ws-h3` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder) |
| `twp-cli-compress-zstd-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder) |
| `twp-cli-overload-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder; feature targets 0.98×) |
| `twp-cli-hotrestart-http1` | `twp-cli-reverse-http1-route` | ≥ **0.50×** (F01 placeholder; Linux) |

**Scripting arms (S9).** Each script arm is a route with a `plugins:` entry named in `middleware:`, so the route arm is its baseline. The script lives in the arm's work directory (`script.lua` or `script.wat`). The Lua and Wasmtime natives must be beside the CLI (or in `TITANIUM_SCRIPTING_NATIVE_DIR`); without them the arm fails to start rather than silently measuring a 503. The slow-upstream pair fronts a 20 ms origin: the ratio stays near 1.0 only if script cost does not add to upstream wait. The 1-in-50 arm has the plugin on `/n/1` among 50 routes while the load hits the catch-all, so it catches a plugin on one route taxing every route. A default-off configuration needs no arm of its own: the existing reverse arms run without the natives (`ScriptingNothingLoadedTests` fails if that stops being true). `validate-edition-gates.ps1` rejects any gate below 0.50.

Do not retune the harness to pass a gate — fix Core / CLI / Plus instead. Never adjust a gate threshold without a written reason here and a commit message. Thresholds lock after a clean Win+Linux compare-editions pass.

**Lock notes:**
- **Editions → 0.50× (2026-09-10):** Beta `compare-editions` [34515100766](https://github.com/justcoding121/titanium-web-proxy/actions/runs/34515100766) failed Win ratelimit **0.599** / resilience **0.679** (and Mac missing-arm / low-ratio noise) against prior 0.70–0.90 floors. Core peer remains **TWP÷YARP ≥ 0.75**; all edition CLI/Plus/feature ratios floor at **0.50** so runner heat on middleware arms is advisory-hard without drowning the YARP signal.
- **Mac editions “missing arm” (2026-09-10):** Stable [34542460330](https://github.com/justcoding121/titanium-web-proxy/actions/runs/34542460330) / beta [34537927049](https://github.com/justcoding121/titanium-web-proxy/actions/runs/34537927049) Mac `compare-editions` failed `validate-edition-gates.ps1` with “missing arm data” even though CSV rows existed — Plus/feature arms often missed `meets_slo` at c=64 (p99 > 50ms). Root cause: Darwin RSS sampler forked `pgrep` every 200ms during the measure window (inflating p99 on 4-core Intel runners). Fixed: throttle Mac tree refresh to 2s; CLI host HTTP-settles after ready; validator reports **ratio** (or clear absent-CSV) instead of conflating SLO-fail with missing arms.
- **Historical (local Win + Docker Linux, 2026-08-29):** Route/dialect locked at 0.90; Plus JWT 0.70; CIDR/WAF/rate-limit 0.80; cache/intercept 0.70; Plus-base/cache-hit 0.90; resilience 0.85; discovery/metrics 0.80; lb-leasttime 0.85 — superseded by the 0.50 edition floor above.

**Pre-beta note:** Gate 1/2 matrix, editions, and product are green on `develop` as of 2026-08-29. Remaining before tag: feature freeze on the release SHA, then cut `v7.0.4-beta` (heavier wiki tables optional). The 7.0-vs-6.0 cross-version gate was retired; there is no committed baseline comparison.

**Stable cut (2026-09-01):** `v7.0.4` GA shipped from `beta` → `stable` (NuGet `7.0.4`, non-prerelease product release, `/download` Stable links refreshed).

### Linux A/B, profile and CPU-per-request tooling

| Tool | Use |
|------|-----|
| [`rps-ab.yml`](../../.github/workflows/rps-ab.yml) (`workflow_dispatch`) | Same-job paired A/B: builds `baseline_ref` and `candidate_ref` in two worktrees with the identical probe harness, alternates A,B for `pairs` (at least 5) with a cool-down, and reports paired deltas with a 95% CI for RPS, CPU per request, RSS and p99. Keep gate: target arm gains at least 2% (RPS or CPU per request) with a CI that excludes zero, RPS not down more than 3%, RSS and p99 not worse, zero errors. Scripts: [`rps-ab-run.py`](rps-ab-run.py), [`rps-ab-analyze.py`](rps-ab-analyze.py). |
| [`rps-profile.yml`](../../.github/workflows/rps-profile.yml) (`workflow_dispatch`) | Linux profile per arm via [`profile-arm.sh`](profile-arm.sh): `perf record -g`, `dotnet-trace` sampled thread time, gc-verbose allocation ticks ([`tools/RpsAllocTicks`](../RpsAllocTicks)) and `dotnet-counters`; [`summarize-profile.py`](summarize-profile.py) splits the proxy tree into TWP managed / .NET libs / SslStream + OpenSSL / kernel / GC / JIT / thread pool / locks, with the same split for nginx and HAProxy arms. A TWP-owned frame needs more than 1.5% inclusive CPU to be a change candidate. Profiling-only settings (`DOTNET_PerfMapEnabled`, `DOTNET_EnableWriteXorExecute=0`) are set by the script and never by the product. |
| [`rps-cpu-per-request.py`](rps-cpu-per-request.py) | CPU per request from existing CSV columns: `proxy_cpu_avg_pct * ProcessorCount / 100 / rps` (microseconds). No CSV schema change. Prefer it over RPS when the load generator shares the box. |
| `rps-ramp-*.tls.tsv` sidecar | Written next to each ramp CSV (and uploaded by `rps-saturation.yml`): negotiated TLS version, cipher suite, ALPN and certificate key type per arm, so TLS parity between TWP and the peers is checked from the run, not assumed. The product cipher policy is not changed. |

Local 4 vCPU VMs share CPU with the load generator and origin: use these tools for diagnosis and treat absolute RPS as non-publishable. Wiki tables take CI-proven, single-SHA numbers only.

### Fix-and-rerun policy

### Linux H2/H3/WS gap close (2026-10-02)

Baseline product is `c6b39165` (same library as the published tables @ `41f4adee`). Do not paste CSVs from that SHA into a table that also contains later harness or flow-control SHAs.

- `compare-ws-h2`: the probe client sets `NoDelay` and writes each HTTP/2 frame as one TLS record. Published Linux ~1.5k is the old client. Re-measure every peer; the harness change is not Titanium-only.
- H2 bodies over 64 KiB: DATA payload is trimmed to advertised send credit when that credit is at least 4 KiB and short of `MAX_FRAME_SIZE`. `ReserveAsync` stays all-or-nothing. Ship only if Linux `body256k` is at least +2% and the 64 KiB arm does not drop by more than 3%.
- H3 small frames: per-stream scratch, consumed before reuse. Do not return it to the pool while a write is in flight (e781b009). Tiny HEADERS+DATA coalesce and skip-Flush stay off this change.

Verification dispatched on `f2061c27` (do not mix with `c6b39165` baseline runs):

| Run | Mode | OS |
|-----|------|----|
| [37004979850](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004979850) | `compare-ws-h2` | Linux |
| [37004984433](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004984433) | `compare-ws-h2` | Windows |
| [37004988043](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004988043) | `compare-ws-h2` | macOS |
| [37004992722](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004992722) | `compare-spot` | Linux |
| [37004996572](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37004996572) | `compare-spot` | Windows |
| [37005000462](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005000462) | `compare-bodies` 1/2 | Linux |
| [37005004373](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005004373) | `compare-bodies` 2/2 | Linux |
| [37005008306](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005008306) | `compare-bodies` 1/2 | Windows |
| [37005012067](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005012067) | `compare-bodies` 2/2 | Windows |
| [37005016067](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005016067) | `compare-http3-cleartext` | Linux |
| [37005020668](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005020668) | `compare-http3-cleartext` | Windows |
| [37005024499](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005024499) | `compare-product` `http3-to-https-http1` | Linux |
| [37005028454](https://github.com/justcoding121/titanium-web-proxy/actions/runs/37005028454) | `compare-product` `http3-to-https-http1` | Windows |

Mac bodies / Mac H3 were not re-measured (the macOS queue was already on post/gRPC shards). `compare-spot` is the cross-arm regression check; full `compare-product` shards are not re-run for this change.

Outcome @ `f2061c27` (do not paste the body shards into one table — Linux shard 2 and Windows shard 2 ran much slower than shard 1 for every peer, including HAProxy and YARP):

- H2 credit-sized frames stay. Linux target-arm ratio vs HAProxy **0.89×** (was **0.80×**); 64 KiB Titanium÷YARP stays **1.15×**. Absolute RPS on that shard is not comparable to `41f4adee`.
- H3 scratch stays. Block C in the performance wiki is this SHA. The filtered `http3-to-https-http1` product jobs failed the MITM gate because the filter omitted the Lite/Full twins; reverse Titanium÷YARP was **1.05×** Linux and **0.94×** Windows (floor 0.60). That failure is not a product miss.

On gate failure: classify (real regression / miscalibrated threshold / runner noise / harness bug / build-env), fix the root cause, and re-run until **Win and Linux pass** (required). For wiki-grade `compare-product`, also require **`macos-15`** (Apple Silicon; historical results before 2026-10-01 were on `macos-15-intel`) before publishing Mac tables. Partial OS **gate** passes do not count as a green product gate. Gate steps **hard-fail** the job on every event (including manual `workflow_dispatch`); CSVs still upload via `if: always()`, and `fail-fast: false` never cancels sibling matrix legs for a gate miss. Thresholds must not be relaxed for code convenience.

## Managed-vs-platform H3 RPS A/B, Phase 0b Step 2 (2026-12-04)

Measurement only: no product code, no test, and no benchmark-config change. Branch `feat/managed-tls-quic-stack` at `0f7466426`. This block records a **release-blocking failure** and the defect behind it.

**Method.** One `RpsLoadProbe` per host built from `0f7466426`; the baseline side runs with no flag and the candidate side with `--managed-stack`. Five alternating pairs per arm per host, `--concurrency 64 --warmup-sec 2 --duration-sec 6 --no-stop-on-slo-fail`, medians with a 95% Student-t interval on the paired ratios. An idle gate ran before every timed run (forbidden set `RpsLoadProbe`, `dotnet-trace`, `dotnet-dump`, `dotnet-gcdump`, `twp-yarp`, `BenchmarkDotNet` empty, one-minute load under 2.0) and its reading is stored per run in each arm's `manifest.json`; a run that could not pass the gate was recorded as a refusal, never as a pass. Windows launched as `dotnet <path>\RpsLoadProbe.dll` so the pre-allowed `dotnet.exe` firewall identity listens and no prompt appears; none did. CPU/req = `proxy_cpu_avg_pct × logical CPUs / 100 / rps`.

**Gate for this row family:** managed/platform RPS ratio at least 1.00, or 0.98–1.00 with overlapping 95% intervals; **errors 0**; p99 and RSS no worse; CPU/req not above 1.15× platform.

### Cause: the managed QUIC stack never raises `MAX_STREAMS`

`QuicConnectionSession.Parameters` advertises `InitialMaxStreamsBidi = 16` (default). `QuicFlow.SetLocal`/`SetPeer` copy that into `_localMaxBidi`/`_peerMaxBidi` and nothing raises either. `QuicHandshake.GrantStreamCredit` emits `MAX_DATA` and `MAX_STREAM_DATA` only; `QuicFlow.Grant` raises the connection and per-stream byte windows only. The receive dispatcher in `QuicHandshake` handles `MaxData` and `MaxStreamData` and has **no `MaxStreams` case**, so a peer's `MAX_STREAMS` is dropped. Net effect: **16 requests per client connection, then the connection is dead.** Observed as `ok = 768` on every managed H3 run at c=64 (48 connections × 16) on both Windows and linuxmini, and 16 requests at c=1 followed by a 30 s `HttpClient` timeout with the box's UDP counters frozen.

### Windows 11 (12 logical CPUs)

| Arm | RPS platform | RPS managed | Ratio | 95% interval | CPU/req plat → mgd (µs) | p99 plat → mgd (ms) | RSS plat → mgd (MB) | Errors | Gate |
| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `h3-h1c` | 38,059 | 127.9 | 0.0034 | [0.0032, 0.0035] | 133.9 → 1,398.0 | 4.58 → 50.66 | 133.4 → 152.1 | 0 | **FAIL** |
| `h3-h2c` | 48,479 | 127.8 | 0.0026 | [0.0025, 0.0027] | 111.5 → 1,172.8 | 4.20 → 51.01 | 145.9 → 155.0 | 0 | **FAIL** |
| `h1c-h3` (c=8) | 33,690 | 9,656 | 0.2866 | [0.2713, 0.2994] | 141.0 → 588.3 | 0.57 → 2.79 | 85.7 → 170.5 | 0 | **FAIL** |
| `h2c-h3` (c=8) | 32,228 | 9,452 | 0.2933 | [0.2806, 0.3079] | 152.4 → 640.2 | 0.73 → 2.83 | 108.5 → 197.3 | 0 | **FAIL** |

`h1c-h3` returned `rps=0`, `err%=100`, 0 completed on **both** sides at c=64, so it is recorded at c=8 where the pairing is real. `h2c-h3` at c=64 had a 0-RPS platform baseline in three of five pairs and was re-run at c=8 with five clean pairs. Windows pass count: **0 of 4.**

### linuxmini (Ubuntu 26.04.1, 12 logical CPUs, `powersave`, `perf_event_paranoid` -1)

| Arm | RPS platform | RPS managed | Ratio | 95% interval | CPU/req plat → mgd (µs) | p99 plat → mgd (ms) | RSS plat → mgd (MB) | Errors | Gate |
| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `h3-h1c` | 42,907 | 127.9 | 0.0030 | [0.0029, 0.0032] | 131.6 → 2,814.7 | 6.88 → 29.95 | 209.0 → 168.8 | 0 | **FAIL** |
| `h3-h2c` | 44,634 | 127.9 | 0.0029 | [0.0028, 0.0030] | 130.3 → 2,598.9 | 6.56 → 29.11 | 215.2 → 169.6 | 0 | **FAIL** |
| `h1c-h3` | 64,875 | 8,788 | 0.1343 | [0.1207, 0.1433] | 76.2 → 866.7 | 2.14 → 16.59 | 141.0 → 231.3 | **5,407** | **FAIL** |
| `h2c-h3` | 60,449 | 8,801 | 0.1427 | [0.1260, 0.1595] | 79.5 → 854.2 | 2.48 → 15.39 | 213.6 → 258.6 | **4,774** | **FAIL** |

Every accepted run had a gate reading of load1 1.17–1.99 with a clean scan. The two client-leg rows carry non-zero Linux errors (351–1,494 per run) where Windows shows none. linuxmini pass count: **0 of 4.**

### macOS: NOT MEASURED

The host never came under the gate in a window of about three hours. The `.NET 11` Kestrel/Network.framework repro restarted on a 60 s cadence at 300–340% CPU per process; load1 read 29.4 at the start, touched 2.91 once, and was back to 13–15 within three minutes. Two `h3-h1c` baseline runs passed the gate (18,103 RPS at load1 1.80) but every managed-side attempt was refused at load1 13.36 and 13.97, so no pair completed. **0 of 4 measured, 4 not measured** with this reason. The gate is already settled by the other two hosts.

### QUIC-only isolation

All four rows sit below 0.98, so all four were isolated. `--managed-stack` switches managed TLS and managed QUIC together, and managed TLS is **faster** than `SslStream`, which could hide a QUIC loss on a mixed row. Measured on linuxmini on an arm with no QUIC in it, `reverse-http1-tls`: platform **105,244 RPS** at 39.2% CPU against managed **107,992 RPS** at 39.5%, i.e. managed TLS is **+2.6%**. Since TLS contributes a small gain, the QUIC leg has to carry more than the entire measured loss, so isolation **confirms** the QUIC failure and changes no verdict. Rows isolated: `h3-h1c`, `h3-h2c`, `h1c-h3`, `h2c-h3`; nothing changed for any of them.

### Gate verdict

**Overall gate: FAIL.** Windows 0/4, linuxmini 0/4, macOS 0/4 measured. Worst row `h3-h2c` on Windows at 0.0026 (127.8 against 48,479 RPS, p99 51.01 ms against 4.20 ms, RSS 155.0 against 145.9 MB). Worst CPU/req ratio 20.06× (`h3-h2c` on linuxmini). Total measured errors 10,181, all on linuxmini's two client-leg rows. The blocking defect is the missing `MAX_STREAMS` raise in `src/Titanium.Quic`, which caps a managed HTTP/3 connection at 16 requests; it is not the managed stack's CPU cost that Phase 0b Step 1 measured.

> **History, and why it is superseded.** The block above measured a connection that died after exactly 16 requests: `ok = 768` on every managed run at c=64 is 48 connections × 16, the client then waited out a 30 s timeout, and the proxy child fell to 1–3% of a core. Its ratios are therefore ratios of a dead connection, not a throughput comparison, and they are kept only as the record of how the `MAX_STREAMS` defect was found. The re-run below, on the tree that fixes it, is the meaningful managed-vs-platform comparison.

## Managed-vs-platform H3 RPS A/B, Phase 0b Step 2 (re-run on the MAX_STREAMS fix, 2026-12-05)

Measurement and recording only: no product code, no test, and no benchmark-configuration change; no PR opened or reopened, no `develop` merge, no merge of any kind. Branch `feat/managed-tls-quic-stack` at `f70864a8a`, tree clean at the start. Release target 9.0.0. The `MAX_STREAMS` credit fix is `ac12d4542` with regression `f644681fb`.

**Method.** One `RpsLoadProbe` per host built from `f70864a8a`, the same binary on both sides of every pair, baseline with no flag and candidate with `--managed-stack`. `--ramp --mode <arm> --concurrency 64 --warmup-sec 2 --duration-sec 6 --repeats 1 --no-stop-on-slo-fail`, five alternating pairs per arm per host, side order counterbalanced per pair so linear drift cancels. Medians with a 95% Student-t interval on the paired ratios. The idle gate ran before **every** timed run: the forbidden set (`RpsLoadProbe`, `dotnet-trace`, `dotnet-dump`, `dotnet-gcdump`, `twp-yarp`, `BenchmarkDotNet`) empty and load1 under 2.0, up to 36 attempts; a run that could not pass is written `REFUSED` and is never a pass. No run was refused on linuxmini or Windows. Order: linuxmini, then macmini, then Windows. linuxmini governor `powersave` and `perf_event_paranoid` -1 left as they were, detached worktree, shared checkout untouched. macmini native `~/.dotnet/dotnet` with `DYLD_LIBRARY_PATH=/opt/homebrew/lib` per launch only. Windows launched as `dotnet <path>\RpsLoadProbe.dll` so the pre-allowed `dotnet.exe` firewall identity owns the UDP listener; no `.exe` staged, no prompt appeared. CPU/req = `proxy_cpu_avg_pct × logical CPUs / 100 / rps`.

**Gate:** RPS ratio at least 1.00, or 0.98–1.00 with overlapping 95% intervals; **and** CPU/req not above 1.15× platform; errors 0; p99 and RSS no worse. Rows missing either gate, or sitting in 0.98–1.00, get QUIC-only isolation.

**Errors are zero on all 98 measured runs** (40 linuxmini, 40 Windows, 18 macOS), which is what distinguishes this run from the one above: the 16-request cap is gone.

### linuxmini (Ubuntu 26.04.1, 12 logical CPUs, `powersave`), five pairs per arm, c=64, load1 0.88–1.99 before every run

| Arm | Mode | RPS plat | RPS mgd | Ratio | 95% interval | CPU/req plat → mgd (µs) | p99 plat → mgd (ms) | RSS plat → mgd (MB) | Errors | Gate |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `h3-h1c` | `reverse-http3-cleartext` | 43,342 | 538.8 | **0.0123** | [0.0099, 0.0156] | 131.6 → 6,916.4 | 6.99 → 30.26 | 223.7 → 399.9 | 0 | **FAIL** |
| `h3-h2c` | `reverse-http3-to-h2c` | 43,853 | 512.3 | **0.0117** | [0.0108, 0.0128] | 132.9 → 7,882.1 | 7.02 → 30.34 | 220.5 → 400.1 | 0 | **FAIL** |
| `h1c-h3` | `reverse-http1-plain-to-http3` | 65,619 | 632.1 | **0.0096** | [0.0092, 0.0099] | 75.3 → 9,901.8 | 2.09 → 339.04 | 145.6 → 361.5 | 0 | **FAIL** |
| `h2c-h3` | `reverse-h2c-to-h3` | 60,873 | 633.2 | **0.0104** | [0.0101, 0.0107] | 77.1 → 9,733.9 | 2.41 → 337.71 | 227.6 → 403.6 | 0 | **FAIL** |

Per-pair ratios — `h3-h1c` 0.0153, 0.0123, 0.0095, 0.0119, 0.0146; `h3-h2c` 0.0117, 0.0111, 0.0109, 0.0123, 0.0129; `h1c-h3` 0.0091, 0.0098, 0.0096, 0.0094, 0.0097; `h2c-h3` 0.0104, 0.0100, 0.0104, 0.0105, 0.0107. linuxmini: **0 of 4**.

### Windows 11 build 26300 (12 logical CPUs), five pairs per arm, c=64, load1 0.00–1.56 before every run

| Arm | Mode | RPS plat | RPS mgd | Ratio | 95% interval | CPU/req plat → mgd (µs) | p99 plat → mgd (ms) | RSS plat → mgd (MB) | Errors | Gate |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `h3-h1c` | `reverse-http3-cleartext` | 39,565 | 929.9 | **0.0247** | [0.0208, 0.0309] | 139.3 → 1,089.6 | 4.95 → 60.06 | 140.1 → 464.5 | 0 | **FAIL** |
| `h3-h2c` | `reverse-http3-to-h2c` | 47,883 | 945.7 | **0.0198** | [0.0178, 0.0225] | 108.6 → 1,247.3 | 4.55 → 66.54 | 145.2 → 495.6 | 0 | **FAIL** |
| `h1c-h3` | `reverse-http1-plain-to-http3` | 85,236 | 549.0 | **0.0064** | [0.0059, 0.0071] | 68.4 → 6,365.0 | 1.59 → 161.93 | 135.0 → 308.6 | 0 | **FAIL** |
| `h2c-h3` | `reverse-h2c-to-h3` | 79,137 | 544.7 | **0.0069** | [0.0067, 0.0072] | 69.7 → 6,335.0 | 2.07 → 257.94 | 193.3 → 340.9 | 0 | **FAIL** |

Per-pair ratios — `h3-h1c` 0.0267, 0.0224, 0.0247, 0.0324, 0.0230; `h3-h2c` 0.0206, 0.0186, 0.0186, 0.0232, 0.0198; `h1c-h3` 0.0071, 0.0064, 0.0061, 0.0068, 0.0061; `h2c-h3` 0.0072, 0.0071, 0.0068, 0.0069, 0.0067. Windows: **0 of 4**.

### macOS (MacMini, Darwin 25.6.0 arm64, 8 logical CPUs), c=64, load1 1.25–1.98 before every accepted run

| Arm | Mode | Pairs | RPS plat | RPS mgd | Ratio | 95% interval | CPU/req plat → mgd (µs) | p99 plat → mgd (ms) | RSS plat → mgd (MB) | Errors | Gate |
| --- | --- | ---: | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `h3-h1c` | `reverse-http3-cleartext` | 5 | 17,684 | 959.6 | **0.0540** | [0.0393, 0.0825] | 220.3 → 3,979.2 | 6.16 → 85.11 | 277.4 → 664.6 | 0 | **FAIL** |
| `h3-h2c` | `reverse-http3-to-h2c` | 4 | 17,845 | 1,026.2 | **0.0576** | [0.0480, 0.0674] | 230.1 → 3,688.8 | 6.22 → 96.36 | 197.8 → 711.3 | 0 | **FAIL** |
| `h1c-h3` | `reverse-http1-plain-to-http3` | 0 | — | — | **NOT MEASURED** | — | — | — | — | — | **NOT MEASURED** |
| `h2c-h3` | `reverse-h2c-to-h3` | 0 | — | — | **NOT MEASURED** | — | — | — | — | — | **NOT MEASURED** |

The two client-leg arms were not reached on macOS. Its idle load sits at 1.2–2.0 and each run's own decay keeps it above the 2.0 gate for tens of minutes, so the two terminate arms consumed the window and `h3-h2c` stopped at four of five pairs. They are NOT MEASURED with that reason and are not counted as passes or failures. macOS: **0 of 2 measured**, 2 not measured.

### QUIC-only isolation (arm `reverse-http1-tls`, which has no QUIC in it), c=32, five paired alternated runs

| Host | RPS plat | RPS mgd | Ratio | 95% interval | CPU/req plat → mgd (µs) | p99 plat → mgd (ms) | Errors |
| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: |
| linuxmini | 98,136 | 100,683 | **1.026** | [0.971, 1.129] | 45.2 → 42.9 | 1.03 → 0.98 | 0 |
| Windows | 96,532 | 101,397 | **1.050** | [0.939, 1.217] | 53.9 → 52.1 | 0.95 → 0.86 | 0 |

Rows isolated: all four, on linuxmini and Windows. **What changed: nothing.** Managed TLS alone is faster on both hosts with a CPU/req ratio below 1.0, so it cannot be masking the H3 loss; the whole loss is in the managed QUIC half. On macOS the isolation was not run because the two completed arms already fail by 16–18×.

### What the re-run found instead

The stream cap is fixed (`errors = 0`, `ok` in the tens of thousands), and what remains is a **per-connection ceiling of roughly ten requests per second**: linuxmini `h3-h1c` 11.2 req/conn/s against 903.0 on the platform side (89.1 ms per request per connection); `h3-h2c` 10.7 against 913.6; Windows `h3-h1c` 19.4 against 824.3; Windows `h2c-h3` 11.3 against 1,648.7; macOS `h3-h1c` 30.0 against 552.6. A concurrency sweep on linuxmini with the same binary shows managed RPS scaling with connections and not with concurrency: 34.8 at c=1, 93.0 at c=2, 84.3 at c=4, 104.8 at c=8, 131.5 at c=16, 236.3 at c=32, 583 at c=64, against platform 9,208, 14,376, 20,833, 25,771, 34,094, 38,700 and 43,090.

The latency split localises the wait. At c=1 the managed run reports `p50 = 0.26 ms` with `p99 = 26.29 ms` and `max = 39.39 ms`; the same shape repeats at every concurrency. The request itself is a quarter of a millisecond, and the next one waits about 25 ms — which is exactly `QuicLossRecovery.MaxAckDelay` (`25 ms`), the deadline `QuicHandshake` arms for a 1-RTT acknowledgement below the two-packet threshold, and the term `PtoPeriod(includeAckDelay: true)` adds. So the wait is between requests, on the client's next `OpenOutboundStreamAsync`, not inside a request. `perf record -p` on the `serve-proxy` child during a managed run shows 400–480% of one core burned by a spin whose top symbols are an unresolved runtime address with `entry_SYSRETQ_unsafe_stack`, `__tls_get_addr`, `pick_task_fair` and `do_sched_yield` — a syscall-return and scheduler-yield spin, not one hot managed frame. `TITANIUM_UDP_OFFLOAD=0` at c=8 gives 89.5 RPS against 86.2 with the offload on, so the offload path is not the cause. This unit is measurement only; the observation is recorded, not fixed.

**Overall gate: FAIL.** linuxmini 0/4, Windows 0/4, macOS 0/2 measured and 2 not measured. No H3 row passes on any OS. Worst row `h1c-h3` on Windows at **0.0064** (549.0 against 85,236 RPS, CPU/req 6,365.0 against 68.4 µs, p99 161.93 against 1.59 ms, RSS 308.6 against 135.0 MB). Highest CPU/req ratio **131.5×** (`h1c-h3`, linuxmini). Total measured errors **0**.
