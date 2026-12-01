**The bulk reference changed shape at `dbf4ffcc1`. Do not compare any number below, or any later bulk number, with a bulk number taken before `dbf4ffcc1`.** Before that commit the 64 KiB bulk cell was one cold transfer per invocation. It is now 16 back-to-back 64 KiB transfers on one open connection, reported per transfer (`OperationsPerInvoke = 16`). The handshake and 100-byte cells did not change shape. The earlier 2026-11-29 table in this folder (bulk platform 129.6 µs against managed 1.820 ms) was taken on an older tree and in the old shape and is replaced by this one.

linuxmini, 2026-12-01, tree `dbf4ffcc1` in a clean detached worktree. Ubuntu 26.04.1 LTS, kernel 7.0.0-44-generic, AMD Ryzen 5 7640HS (6 physical cores, 12 logical), .NET SDK 10.0.404, runtime 10.0.15. BenchmarkDotNet 0.14.0, one warmup, ten iterations, one invocation, one launch, three separate Release process launches (`run1` to `run3`) with `--filter "*Quic*"`. The CPU governor was `powersave` before and after every launch and was not changed; `perf_event_paranoid` read -1 and was not changed.

The platform half of these cells is `System.Net.Quic` over the `libmsquic` 2.6.4 build extracted under `~/opt/msquic/extract`, reached with `LD_LIBRARY_PATH` and `TITANIUM_QUIC_PLATFORM_LISTENER=1`. `TITANIUM_MANAGED_AESGCM`, `TITANIUM_UDP_OFFLOAD` and `TITANIUM_SOAK_SECONDS` were unset, so the managed arm carries the shipped Linux default, the managed AES-GCM.

Each `runN-<cell>.json` is the full exporter output for one class in one run, both arms. Medians below are the median of the three run medians, which is also the p50 (the `Median` column is the 50th percentile). A ratio is the platform time divided by the managed time, so above 1.00 means managed is faster. The p95 column is BenchmarkDotNet's `P95`, also the median of the three runs.

| Cell | Platform median | Managed median | Ratio |
| --- | ---: | ---: | ---: |
| Handshake, loopback | 2.302 ms | 1.183 ms | 1.95 |
| 100-byte exchange, 50 on one stream | 52.35 µs | 29.44 µs | 1.78 |
| 64 KiB, loopback, 8 KiB writes, 16 back-to-back, per transfer | 160.8 µs | 208.7 µs | 0.770 |

The bulk cell in detail, per transfer:

| Arm | Mean (median of runs) | Median (p50) | p95 | Allocated per transfer |
| --- | ---: | ---: | ---: | ---: |
| Platform | 155.5 µs | 160.8 µs | 190.8 µs | 67,190 B |
| Managed | 209.9 µs | 208.7 µs | 257.3 µs | 66,616 B |

Run medians for the bulk cell, platform then managed: 156.3, 160.8, 183.1 µs and 187.4, 208.7, 235.0 µs. The managed side is the loose one on this machine: run 3 has a mean of 289.0 µs against a median of 235.0 µs and a p95 of 490.3 µs, so read the median and not the mean.
