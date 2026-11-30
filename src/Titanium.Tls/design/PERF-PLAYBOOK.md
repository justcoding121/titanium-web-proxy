Parity work for the managed TLS and QUIC stacks. A direct fix is a cause already identified in the code. A playbook entry is a hypothesis: record it before the change, re-measure, then keep or revert.

The unit and full-test jobs exclude `TestCategory=Perf` until the managed-stack workflow runs that category. Run the guards with `--filter TestCategory=Perf`.

## Parity cells, three operating systems

Re-measurement on 2026-11-29 at `4ddf70612`, after D1 through D4. Three Release BenchmarkDotNet runs per OS, median of the three run medians. A ratio is the platform median divided by the managed median on every cell, including bulk. `PASS` is `>= 1.00`; `PASS (noise)` is `0.98..<1.00` with overlapping 99.9% intervals; anything else is `FAIL`.

The machine and protocol tables are in `wiki/Performance-Local-Lab.md`; the per-run exports are under `src/Titanium.Tls/design/perf-baselines/<machine>/` and `src/Titanium.Quic/design/perf-baselines/<machine>/`. "Before" is the 2026-11-27 run of the same cell on this PC for the Windows rows, and the `linuxmini.md` figures for the QUIC rows; the TLS comparisons had not been run on linuxmini or macmini before, so those before cells are blank.

| OS | Cell | Before | Now | 99.9% overlap | Verdict |
| --- | --- | ---: | ---: | --- | --- |
| Windows | TLS full handshake, loopback | 0.75 | 1.13 | yes | `PASS` |
| Windows | TLS full handshake, in-memory | 0.69 | 1.17 | yes | `PASS` |
| Windows | TLS resumed handshake, loopback | 1.25 | 2.09 | no | `PASS` |
| Windows | TLS resumed handshake, in-memory | 1.23 | 1.61 | no | `PASS` |
| Windows | TLS 256 MiB, loopback, 16 KiB writes | 0.99 | 0.99 | yes | `PASS (noise)` |
| Windows | TLS 256 MiB, loopback, 64 KiB writes | 1.01 | 1.01 | yes | `PASS` |
| Windows | TLS 256 MiB, in-memory, 16 KiB writes | 1.13 | 1.31 | yes | `PASS` |
| Windows | TLS 256 MiB, in-memory, 64 KiB writes | 1.14 | 1.37 | yes | `PASS` |
| Windows | TLS 100-byte exchange, loopback | 1.15 | 1.13 | yes | `PASS` |
| Windows | TLS 1 KiB exchange, loopback | 1.47 | 1.08 | yes | `PASS` |
| Windows | TLS 100-byte exchange, in-memory | 1.11 | 1.26 | yes | `PASS` |
| Windows | TLS 1 KiB exchange, in-memory | 1.05 | 1.17 | yes | `PASS` |
| Windows | QUIC handshake, small, bulk | — | — | — | managed-only, no platform listener on Windows |
| linuxmini | TLS full handshake, loopback | — | 0.74 | yes | `FAIL` |
| linuxmini | TLS full handshake, in-memory | — | 0.69 | no | `FAIL` |
| linuxmini | TLS resumed handshake, loopback | — | 0.81 | yes | `FAIL` |
| linuxmini | TLS resumed handshake, in-memory | — | 0.62 | yes | `FAIL` |
| linuxmini | TLS 256 MiB, loopback, 16 KiB writes | — | 1.06 | yes | `PASS` |
| linuxmini | TLS 256 MiB, loopback, 64 KiB writes | — | 0.68 | no | `FAIL` |
| linuxmini | TLS 256 MiB, in-memory, 16 KiB writes | — | 1.19 | yes | `PASS` |
| linuxmini | TLS 256 MiB, in-memory, 64 KiB writes | — | 2.17 | no | `PASS` |
| linuxmini | TLS 100-byte exchange, loopback | — | 1.13 | no | `PASS` |
| linuxmini | TLS 1 KiB exchange, loopback | — | 1.10 | no | `PASS` |
| linuxmini | TLS 100-byte exchange, in-memory | — | 0.97 | yes | `FAIL` |
| linuxmini | TLS 1 KiB exchange, in-memory | — | 0.99 | yes | `PASS (noise)` |
| linuxmini | QUIC handshake, loopback | 0.661 | 0.68 | no | `FAIL` |
| linuxmini | QUIC 100-byte exchange, 50 on one stream | 0.434 | 0.35 | no | `FAIL` |
| linuxmini | QUIC 64 KiB, loopback, 8 KiB writes | 0.068 | 0.07 | no | `FAIL` |
| macmini | all TLS and QUIC cells | — | — | — | managed-only: the platform TLS provider refuses TLS 1.3, and no platform QUIC listener was started |

Twelve of the twelve Windows TLS cells pass. linuxmini passes six of twelve TLS cells and none of the three QUIC cells. macmini contributes managed-only numbers and no parity verdicts.

Of the twenty-seven cells that carry a platform reference, eighteen pass and nine fail. One of the eighteen passes in the noise band: Windows loopback 16 KiB bulk at 0.99, with overlapping intervals, and linuxmini in-memory 1 KiB exchange at 0.99 the same way. The nine failures are the four linuxmini TLS handshake rows at 0.74, 0.69, 0.81, and 0.62; the linuxmini loopback 64 KiB bulk row at 0.68; the linuxmini in-memory 100-byte exchange at 0.97; and the three linuxmini QUIC rows at 0.68, 0.35, and 0.07.

### What the two linuxmini TLS bulk rows mean

The platform 256 MiB cell on linuxmini moves between two modes and the managed cell does not, so the loopback rows at 16 KiB (1.06) and 64 KiB (0.68) writes are one unstable platform reference rather than two independent results. Across the three main runs and three extra bulk-only runs the platform medians at 16 KiB writes were 115.4, 166.6, 166.1, 164.7, 166.0, and 165.5 ms; the managed medians were 154.9 to 156.8 ms in all six. At 64 KiB writes the platform medians were 100.7, 105.6, 109.0, 97.2, 107.2, and 107.5 ms against 154.5 to 156.8 ms managed. The in-memory 64 KiB row shows the same split (120.2, 120.1, and 121.9 ms platform against 54.1 to 55.8 ms managed), while in-memory 16 KiB is the one bulk size where the platform is consistently faster (66.1 to 66.5 ms against 54.3 to 55.9 ms). Take the 16 KiB rows as the bulk evidence and treat the 64 KiB rows as a reference that needs a longer platform sample before anyone acts on them.

### What the linuxmini handshake rows mean

The platform handshake on linuxmini is about 0.87 ms, which is 2.7 times faster than the same cell on this PC (2.39 ms in-memory), while the managed handshake is 1.28 ms against 2.03 ms. The managed win on Windows is therefore a slower platform reference, not a faster managed stack: the managed handshake is 1.9 times faster on linuxmini than on Windows and the platform handshake is 2.7 times faster. The 0.69 to 0.81 ratios are the honest cross-OS verdict and the Windows 1.13 to 1.17 rows should not be read as evidence that the managed handshake is at parity in general.

The platform's resumed handshake is not faster than its own full handshake on linuxmini (1.047 against 1.042 ms on loopback, 0.877 against 0.875 ms in-memory), so the platform half of the resumed cells may not be resuming at all. The managed half does resume: the benchmark throws if `AcceptedResumption` is false.

### macmini platform TLS

Every platform TLS cell on macmini failed in setup with `PlatformNotSupportedException: The requested security protocol is not supported`, raised from `System.Net.SslProtocolsValidation.ValidateContiguous` when `SslStream` is asked for `SslProtocols.Tls13`. A standalone probe on that machine confirmed the platform stack cannot complete TLS 1.3 at all, including against an OpenSSL 3.5.9 `s_server -tls1_3`; it negotiates TLS 1.2 when neither side forces 1.3. The managed stack speaks only TLS 1.3, so a TLS 1.2 platform cell would not be a peer. The platform TLS comparison stays on Windows and linuxmini.

### Where the remaining gap is

The managed QUIC gaps on linuxmini are handshake 0.68, small 0.35, and bulk 0.07. Across D3 and D4 the handshake went from 0.355 to 0.68 and the bulk cell from 0.012 to 0.07, and managed bulk still allocates about 355 KB per 64 KiB against 68 KB platform. The small cell moved the wrong way between the D3 run (0.434) and this one (0.35). The linuxmini TLS gap is the handshake, at 0.69 to 0.81, plus the in-memory 100-byte exchange at 0.97. Those four TLS cells and the three QUIC cells are what the playbook entries below are for.

## Direct (certain)

Before numbers are the measurements already on record. After is filled when the fix is re-measured (3 runs, median).

| Id | Cause | Cell before | After |
| --- | --- | --- | --- |
| D1 | X25519 field arithmetic: three `BigMul` calls per scaled product, bit-emulated carries, and an inversion that multiplies on almost every exponent bit | 767 µs per scalar multiplication. Windows full handshake 0.75, in-memory 0.69. linuxmini QUIC handshake 0.355 | This PC, tiering off, 200 calls: 216, 221, 262 µs, median 221 µs. The 60 µs gate is still missed. RFC 7748, Wycheproof, Ed25519, a BigInteger ladder, and max-bound limbs passed |
| D2 | Eager handshake buffers on the large object heap, kept for the life of the connection | Windows idle 961 KB per connection against 84 KB platform. The guard on this PC measured 866151 managed bytes against 20896 platform bytes, and 664 bytes allocated per 1 KiB record after warmup | Handshake buffers are exact-size arrays, released once the handshake is idle, and kept again after the first application record. Steady-state sync records allocate 0 bytes across 1000 records. The idle gap was not in the engine. A walk of the 200 held streams found about 4 KB of managed state per stream, but each socket keeps a reference to the buffer its last read used (the cached receive event args), so the 16645-byte receive buffer stayed reachable after the stream dropped it: 33 KB per connection pair. Receive buffers now come from an exact-size shared pool, so that reference points at a shared buffer. The handshake output, the ClientHello flight writers and the join writer are reused and pooled, the handshake secrets, key shares, key schedule and transcript hash are disposed once connected, and the pump no longer copies each flight with ToArray. One handshake now allocates 181400 bytes (was 220456) and does not reach the large object heap; the budget is 199540. Steady-state sync records still allocate 0 bytes across 1000 records. Idle on this PC is 9834 managed bytes against about 20900 platform bytes (was 43212). Windows loopback and in-memory handshakes (3 BenchmarkDotNet runs, median of medians, platform over managed): full 3.653 ms over 3.185 ms = 1.15 and 2.535 ms over 2.205 ms = 1.15; resumed 3.585 ms over 1.614 ms = 2.22 and 2.511 ms over 1.074 ms = 2.34. The idle gate passes |
| D3 | Stream bytes stored one byte at a time, and every STREAM frame copies every byte the connection has already received | linuxmini QUIC 64 KiB bulk 0.012, about 136 MiB allocated per 64 KiB. The guard on this PC allocated 10960522584 bytes in the first 50 echoes of 64 KiB and 75918811144 bytes in the last 50, on one connection | Stream payload lives in pooled 16 KiB blocks. `QuicSendBuffer` copies each write in with `Span.CopyTo`, credits bytes against the peer's limits with a cursor instead of moving them between lists, hands frames a view over the block instead of `ToArray()`, and rewinds the cursor when a packet is refused instead of `InsertRange`. Blocks return to `ArrayPool` once every byte in them has been framed. `QuicReceiveRing` replaces the unbounded `List<byte> Delivered` and is bounded by the receive window because `TryExtendReadWindow` releases the blocks the application read, so memory is O(window) rather than O(bytes transferred). `QuicReassembly` writes in-order bytes straight into the sink with no `data.ToArray()`, holds out-of-order pieces in rented buffers, and `PushCrypto` appends into a pooled writer the TLS engine reads without copying. The two `QuicAckRange[32]` arrays each datagram allocated became per-connection scratches. Steady state on this PC is 6168 bytes per 64 KiB echo through the flow layer, under the 8192 target. Over loopback the whole connection allocates 839230 bytes per 64 KiB echo (3 runs: 840082, 834839, 839230), flat rather than growing, against 10960522584 in the first group and 75918811144 in the last before; the rest is the per-datagram work D4 owns. The quadratic guard passes 3 of 3. linuxmini 3 runs, medians of medians, platform over managed: bulk 64 KiB 134.6 µs over 2231.1 µs = 0.060 (was 0.012), small 41.15 µs over 118.49 µs = 0.347 (was 0.306). The platform half of both cells needs `LD_LIBRARY_PATH` to point at a `libmsquic` build |
| D4 | Per-datagram clear of a 64 KiB buffer, a fresh array per datagram, a linked cancellation source per receive, and a 1 ms delay when a timer is due | Folded into the QUIC small (0.347) and bulk (0.060) cells | Three earlier attempts were reverted because the UDP bulk echo then read zero bytes, and none of them printed the close error. The guard now reports the close state, error code, and stateless-reset flag when a read returns 0, so the cause of any EOF is on record. Each of the six changes landed alone, after the guard and the QUIC unit suite passed, and no read returned 0 bytes in any run: (1) ciphertext buffers (drained datagrams, the session and listener receive buffers, staged sealed packets, the sealed packet buffer) return to the pool without clearing, plaintext buffers zero only the used prefix, and `SealLong` pads in a stack buffer up to 1500 bytes (a rented array above that) and clears the padding tail explicitly because PADDING frames must be 0x00; (2) a flush polls into one rented 64 KiB buffer and sends slices of it instead of one array per datagram plus a list and `ToArray()`; (3) each receive loop keeps one cancellation source and resets it with `TryReset()` instead of linking a new one per receive; (4) the 1 ms delay is gone, and a connection that idle-timed out or took a stateless reset reports no timer, which was the case that kept a deadline due forever (tests assert the next deadline is null or later than now after the loss, probe, idle, and pacing timers fire); (5) a read flushes only when it raised the flow-control window, and that is the only frame a read stages, because ACKs from receive are flushed by the receive loops; (6) a STREAM packet is sized to the path datagram (1200 until a probe validates more) less the short header, the tag, and the frame header, instead of 1000 bytes, and the frame is written into a rented buffer that is zeroed after sealing. The guard flakes on its own timing bound about 1 run in 4 on this PC with or without these changes (5 of 20 before the timer change, 7 of 20 after), and its allocation bound and EOF check never failed. linuxmini 3 runs, medians of medians, platform over managed: bulk 64 KiB 134.0 µs over 1964.2 µs = 0.068 (was 0.060), small 44.49 µs over 102.42 µs = 0.434 (was 0.347), handshake 1.662 ms over 2.515 ms = 0.661. Managed bulk still allocates about 346 KB per 64 KiB against 66 to 83 KB platform, so the remaining gap is not per-datagram clearing or timers |

## Playbook entries

Each entry, when it is tried, has:

- an id (`PT1`, `PQ1`, ...)
- the cell and its current ratio
- the hypothesis and the evidence for it
- the exact change, with commit sha
- the re-measurement (3 runs, median, confidence interval)
- **Keep** or **Revert**, with the reason

### PT0a. UInt128 products

- Cell: X25519 scalar multiplication, median 221 µs after D1 (60 µs gate).
- Hypothesis: accumulating each product in `UInt128` lets the JIT emit `mul` instead of a helper. Evidence: D1 still spends the ladder in `Accum`.
- Change: `Accum` multiplied with `UInt128` and added the high halves explicitly. Not committed.
- Re-measurement: 332, 425, 335 µs, median 335 µs. No confidence interval; three probe runs, tiering off.
- **Revert.** About 1.5 times slower than `Math.BigMul`.

### PT0b. SkipLocalsInit

- Cell: same ladder, median 221 µs.
- Hypothesis: the ladder and the field methods zero dozens of locals on entry, and `[SkipLocalsInit]` plus the already unrolled product schedule removes that.
- Change: not applied. `Titanium.Managed.Common.props` sets `AllowUnsafeBlocks` to false, and `[SkipLocalsInit]` does not compile without unsafe. The multiply and square schedules are already straight-line.
- **Revert** (not landed). `[SkipLocalsInit]` needs unsafe, and the shared props forbid it. The product schedule is already straight-line.

### PT0c. Platform scalar multiplication

- Cell: same ladder, median 221 µs. The pre-authorized fallback after two missed rounds.
- Hypothesis: Windows CNG `curve25519` (BCrypt ECDH) and Linux `EVP_PKEY_X25519` are the platform implementation the 60 µs budget was measured against.
- Change: import a private blob and a public blob on a cached ECDH provider, then `BCryptSecretAgreement` and `BCryptDeriveKey` with `TRUNCATE`, and reverse the raw secret. Not committed. Linux libcrypto was written the same way and not measured on this PC.
- Re-measurement: 290, 283, 287 µs, median 285 µs. Slower than the managed ladder. A PKCS#8 import through `ECDiffieHellman` was 442, 445, 490 µs.
- **Revert.** Each call imports two keys, so the platform path does not reach 60 µs and it regresses the managed ladder. The managed ladder stays the implementation on every OS. FIPS policy still does not offer this group.

### PT1. Fixed-base Edwards comb for X25519 keygen

- Cells: linuxmini TLS full handshake loopback 0.74 and in-memory 0.69; resumed handshake loopback 0.81 and in-memory 0.62 (each handshake, resumed or not, generates one X25519 key share per side).
- Profile (linuxmini, `perf record -F 2000 -g` with `DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0`, governor `performance`, new `probe handshake-loop managed memory` probe, 7100 to 7230 managed in-memory handshakes at 1107 to 1127 µs each, platform 823 µs): `Curve25519Field.Mul` 16.0%, `Square` 11.1%, `Carry` 4.3%, `X25519.ScalarMult` self 2.0% and `MulSmall` 0.8% of all samples, and `X25519.ScalarMult` is 35.6% inclusive of all samples. Stopwatch ticks around `X25519.PublicKey` and `X25519.TryAgree` (temporary, not committed) put the two base-point-9 keygen ladders at 281 to 290 µs per handshake, which is 25.4% to 25.7% of the handshake, and the two agreement ladders at 282 to 286 µs, another 25%. One warmed ladder is 127 to 133 µs on this machine (tiered, 1.5 s warm-up, 2000 calls). The platform handshake is 823 µs end to end, so the four ladders alone are 69% of that budget.
- Gate: the keygen ladders are above the 25% bar, so PT1 is allowed. PT0 is not repeated: the variable-base ladder is untouched.
- Hypothesis: the two keygen ladders run on the fixed point 9, so a precomputed table of multiples of the Ed25519 base point (radix-16 signed digits, 32 position tables of 8 affine multiples, the layout used by the reference Ed25519 implementation) replaces 255 ladder steps by 64 mixed additions and four doublings, plus one inversion to map (X : Y : Z) back to the Montgomery coordinate u = (Z + Y) / (Z - Y). Expected cost is about 750 field operations against about 2560, which is 40 to 50 µs against 130 µs, or about 170 µs saved per handshake (15%).
- Constant time: every digit selects its table entry by scanning all 8 entries with a mask, negates with a mask, and the recoding and the additions have no secret-dependent branches or indexes. Checked by the RFC 7748 vectors, a `BigInteger` differential against the existing ladder on random and edge scalars, and the C2-style timing test.

- Change, attempt 1 (not committed): `X25519FixedBase` (new file: 32 position tables of 8 affine entries built on first use with Montgomery batch inversion, signed radix-16 recoding, masked table scans, masked swap negation, `ConditionalMove` added to `Curve25519Field`), `X25519.PublicKey` routed to it, and the `BigInteger`, BouncyCastle and ladder differential tests plus a fixed-versus-random timing test for `PublicKey`. All 39 X25519, key-exchange and Wycheproof tests passed on this PC in Release, and the steady-state loop probe went from 1103 to 1127 µs down to 928 to 933 µs per in-memory handshake (-16%), matching the prediction.
- Re-measurement, attempt 1 (linuxmini, 3 BenchmarkDotNet runs, same session, platform over managed, baseline run first on the same tree minus the change): full loopback 1.442 ms to 1.455 ms (0.737 to 0.717), full in-memory 1.278 ms to 1.535 ms (0.693 to 0.567), resumed loopback 1.330 ms to 1.368 ms (0.789 to 0.758), resumed in-memory 1.519 ms to 1.200 ms (0.577 to 0.728). Three of four cells did not improve by 3% and in-memory full got 20% worse.
- Why the steady-state gain did not show: each BenchmarkDotNet cell here is one warm-up invocation and ten invocations of 20 handshakes, about 0.3 s in total. A new `handshake-cold` probe prints the per-handshake time in blocks of 20 in a fresh process: 5157, 2037, 2008, 1972, 2005, 1963, 1990, 1854 µs and only then 1254, 1242, 1216 µs, repeatably (three processes). The platform stack in the same probe is 2630 then 933, 918, 902 µs. With `DOTNET_TieredCompilation=0` the managed blocks are 6676 then 1227, 1126, 1153 µs and BenchmarkDotNet reads full loopback 1.147 ms and in-memory 945 µs (ratios 0.902 and 0.912). A `perf record -F 10000` of the first eight blocks puts `Curve25519Field.Accum`, `Carry`, `Mul`, `Square`, `AddCarry`, and `Shift51` in `[QuickJitted]` tier-0 code at 14.7%, 6.3%, 4.2%, 3.0%, 2.5%, and 1.3% of all samples: the field arithmetic is the first thing the handshake runs 1000 times and it runs unoptimized until the tiering delay elapses. The new table and addition code started in tier-0 too, which is why the comb looked worse in the one cell where it was timed through the tier-0 window.
- Decision: **Revert** attempt 1 (never landed; the patch is kept off-tree). The hypothesis is intact in steady state but the measured cell is dominated by the tier-0 window, so the next entry is PT6, which removes the window; PT1 is then re-tried on top of it as PT1b.

### PT6. Skip tier-0 for the field arithmetic

- Cells: the same four linuxmini handshake cells at 0.74, 0.69, 0.81, and 0.62 (this entry is not on the original list; it is the cause the PT1 profile found).
- Evidence: see PT1 above. In a fresh process the first 160 handshakes take about 2.0 ms each and the next ones 1.2 ms, and the cell is the median of ten blocks that straddle that boundary. `DOTNET_TieredCompilation=0` takes full in-memory from 1.278 ms to 945 µs in BenchmarkDotNet. `perf` shows 32% of the cold-phase samples in tier-0 field arithmetic.
- Hypothesis: `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` on `Mul`, `Square`, `MulSmall`, `Carry`, `ConditionalSwap`, `Invert`, `SquareTimes`, `ToBytes`, and `FromBytes` makes those methods compile fully optimized on the first call, with `Accum`, `AddCarry`, and `Shift51` inlined into them, and removes most of the 2.0 ms window without touching the arithmetic.
- Change: `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` on `Curve25519Field.FromBytes`, `ToBytes`, `Invert`, `Mul`, `Square`, `MulSmall`, `SquareTimes`, `ConditionalSwap`, and `Carry` (`X25519.ScalarMult` already had it). No arithmetic changed. Commit sha in the git log under the subject "perf(tls): compile the field arithmetic fully optimized on first call".
- Cold probe after the change (three fresh processes, blocks of 20 in-memory managed handshakes, µs each): 4509, 1319, 1201, 1214, 1219, 1207, 1235 and the same flat 1.2 ms for every later block; before the change blocks 2 to 8 were 1.85 to 2.12 ms.
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs, median of the run medians, baseline taken on the same tree minus the change in the same session): managed full loopback 1.442 ms to 1.358 ms (-5.8%), full in-memory 1.278 ms to 1.185 ms (-7.3%), resumed loopback 1.330 ms to 1.044 ms (-21.5%), resumed in-memory 1.519 ms to 0.880 ms (-42%). Platform over managed in the full 3-run suite afterwards: full loopback 0.768, full in-memory 0.730, resumed loopback 1.006, resumed in-memory 1.029. Side effects: managed QUIC handshake 2.262 ms to 1.483 ms (ratio 0.679 to 1.024, same ladder). Untouched cells in the same full run: bulk loopback 16 KiB 155.6 ms, 64 KiB 156.7 ms, in-memory 16 KiB 54.3 ms, 64 KiB 56.0 ms; 100-byte exchange loopback 17.91 µs, in-memory 11.69 µs; 1 KiB exchange loopback 18.08 µs, in-memory 12.88 µs (a separate small-exchange-only 3 runs read 17.50, 11.68, 18.18, 12.39 µs, so the 12.88 reading is run noise on a cell that never calls the field code). The 100-byte in-memory exchange now reads 1.020 and 1.007 platform over managed in two separate 3-run sets on this tree, so the 0.97 in the sub-plan 05 table was one noisy managed run (run medians 12.6, 11.6, 12.1 µs).
- Tests: 83 X25519, key-exchange, Wycheproof X25519, Ed25519, hybrid, and client/server handshake tests pass in Release on this PC (the `Slow` and `TimingSideChannel` categories excluded, as nothing in the arithmetic changed); `TestCategory=Perf` 3 of 3.
- **Keep.** Four cells improved by 5.8% to 42% and none regressed.

### PT1b. Fixed-base comb for X25519 keygen, on top of PT6

- Cells: linuxmini TLS full handshake loopback 0.77 and in-memory 0.73 after PT6 (the resumed cells passed at 1.006 and 1.029 once PT6 landed; this entry takes them further).
- Hypothesis: the same as PT1. PT1 was set aside only because the cell's tier-0 window hid it. With PT6 in, a cold in-memory handshake is a flat 1.2 ms, and the two keygen ladders are 25% of that.
- Change: PT1's `X25519FixedBase` and `ConditionalMove`, `X25519.PublicKey` routed to it, the differential tests, and `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` on every method of the new class that runs per key (`PublicKey`, `Recode`, `Select`, `MixedAdd`, `Double`, `Add`, `BuildTable`, `Canonical`), so the comb does not repeat the tier-0 mistake. The table is built once, on the first key (a few milliseconds in the first warm-up handshake).
- Tests on this PC in Release: 108 of 108 pass (X25519, differential against the ladder on 40 edge scalars and 2000 random scalars, `BigInteger` on 16, BouncyCastle `GeneratePublicKey` on 256, RFC 7748, key exchange, hybrid, Wycheproof X25519, client and server handshake, interop). The new timing test of `PublicKey` against a fixed and random scalar (100,000 samples) reports Welch t of -0.55 (fixed 76.7 µs, random 76.7 µs on this PC), against the bound of 10; the ladder test reports -0.71 (226.2 and 226.3 µs).
- Cold probe (three processes, in-memory managed, blocks of 20 handshakes, µs): 4652, 1131, 1001, 1016, 1025, 1049 and a flat 1.0 to 1.06 ms afterwards, against 1.2 ms before. Steady-state loop 925 µs.
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs, median of the run medians, against the PT6 run): full loopback 1.368 ms to 1.191 ms (-12.9%), full in-memory 1.208 ms to 1.004 ms (-16.9%), resumed loopback 1.036 ms to 0.848 ms (-18.1%), resumed in-memory 0.852 ms to 0.665 ms (-22.0%). Platform over managed: 0.877, 0.876, 1.244, 1.313. The managed QUIC handshake went from 1.483 ms to 1.310 ms (ratio 1.024 to 1.191). Other cells in the same full 3-run suite: bulk loopback 16 KiB 156.6 ms, 64 KiB 156.0 ms, in-memory 16 KiB 55.8 ms, 64 KiB 55.6 ms; 100-byte exchange loopback 17.57 µs and in-memory 12.22 µs, 1 KiB exchange loopback 18.55 µs and in-memory 12.29 µs; QUIC small 101.6 µs and bulk 1.650 ms. None of those code paths calls the key generator, and the in-memory exchange cells read 11.68 and 12.22 µs in two sets of three runs on trees that differ only in code the record path never runs, so that cell flips between 11.7 and 12.2 µs on its own.
- **Keep.** Four cells improved by 12.9% to 22.0% and none that the change can reach regressed. The two full-handshake cells still fail at 0.877 and 0.876.

### PT5a. Seal several records into one transport write

- Cell: linuxmini TLS 256 MiB, loopback, 64 KiB writes, 0.63 to 0.68.
- Confirmation before spending a round on it: the platform medians at 64 KiB writes are 100.7, 105.6, 109.0, 97.2, 107.2, 107.5 ms in the six runs on record and 108.9, 98.7, 98.5 ms in the three runs after PT6, so across nine runs the platform side sits in a 97 to 109 ms band, and the managed side sits at 154.5 to 156.8 ms in all nine. The instability the 2026-11-29 report describes belongs to the 16 KiB platform row (115.4 ms once, 164.7 to 166.6 ms otherwise). The 64 KiB row is therefore a stable platform reference and a real gap, not one more flaky platform sample.
- Profile (`strace -f -c` on `probe bulk <stack> loopback 65536 1`, a new probe that repeats the benchmark's transfer): the platform issues 8196 `sendto` calls and 32775 `recvmsg` calls for 256 MiB, which is 32 KiB per send and 8 KiB per receive; the managed stack issues 16387 `sendto` calls and 16259 `recvmsg` calls, which is one 16 KiB record per send. `perf record` of the managed transfer puts 38.99% of all samples in `send` (`tcp_sendmsg` 36.4%), because loopback runs the receive path inline in the sender's system call, so the number of sends is the cost. In `probe bulk`, a fresh managed connection moves 256 MiB in 87 to 93 ms on its first transfer and in 160 to 166 ms on later ones (in memory it is 57 to 67 ms throughout), so the loopback cell has a fast mode and a slow mode on the managed side as well, and the first transfer in a process is always the fast one.
- Hypothesis: `TlsStream.WriteLocked` and `WriteAsyncSlow` call `_inner.Write` once per 16 KiB record. When one `Write` spans several records, sealing up to four records into one rented buffer and writing them with a single transport call halves or quarters the `sendto` count for a 64 KiB write, the same shape as the platform's coalescing, with no idle memory cost (the buffer is rented per call). A key update, if one is due between records, flushes the batch first, so record order is unchanged.

- Change: for a write longer than one record on a `NetworkStream`, `WriteBatchedLocked` and `WriteBatchedAsync` rent `4 x 16,406` bytes from the array pool, seal consecutive records into it, and call the transport once per full batch and once for the remainder. A pending key update (`KeyUpdateResponseNeeded`, `WriteKeyUpdateDue`, `SendKeyUpdate`) flushes the batch before the update goes out, and a cancelled flush still marks the stream broken. Writes of one record or less, and every other transport type, take the old path. New test `MultiRecordWritesStayInOrderAcrossKeyUpdates` (sync and async writes of 16,385, 65,536, 65,537, and 300,000 bytes, each after `UpdateKeys`, checked by SHA-256).
- First attempt, rejected before it landed: the batching applied to every transport. The in-memory transport (a 32 KiB blocking pipe) then made the managed 64 KiB in-memory cell go from 55.6 ms to 110 and 114 ms (platform 125 ms; the platform stack coalesces to 32 KiB and pays the same penalty), because a write larger than the pipe blocks the writer until the reader drains it. A batch of two records did not help (121 ms). The change is therefore limited to a socket stream, where the cost it removes (one system call per record) exists. That is the real-world case; an in-process pipe has no such cost.
- Probe after the change: `strace -f -c` on the managed 64 KiB loopback transfer shows 4099 `sendto` calls (was 16,387), `probe bulk` reads 77 to 108 ms per 256 MiB on every iteration (was 160 to 166 ms after the first) and the platform 111 to 133 ms in the same session.
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs, median of the run medians, same-session 3-run full suite, platform over managed): bulk loopback 64 KiB 156.0 ms to 104.9 ms (-32.7%), ratio 0.68 to 1.017 (platform 106.7 ms; the other full run with the unrestricted batching read 1.192 at 94.9 ms against 113.1 ms). Other cells in the full suite: bulk loopback 16 KiB 162.4 ms (1.066), in-memory 16 KiB 59.0 ms and 64 KiB 57.2 ms (both within the 55 to 59 ms band of the earlier suites), 100-byte exchange loopback 18.8 µs and in-memory 12.75 µs (0.958 here; this cell reads 0.953 to 1.020 across suites on code the change cannot reach), 1 KiB exchange loopback 19.4 µs and in-memory 13.9 µs, handshakes, QUIC unchanged within run noise.
- Tests: 240 of 240 `Titanium.Tls.Tests` pass in Release on this PC (the `Slow` and `TimingSideChannel` categories excluded, as before).
- **Keep.** The cell improved by 32.7% and no cell the change can reach regressed.
### Constant-time evidence

C2 (`ScalarMultTimingDoesNotSeparateFixedFromRandom`, 100,000 samples) passed on the D1 ladder. The absolute Welch t stayed at or below 10, which is the test's bound.
