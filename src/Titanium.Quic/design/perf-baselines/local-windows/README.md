**The bulk reference changed shape at `dbf4ffcc1`. Do not compare any number below, or any later bulk number, with a bulk number taken before `dbf4ffcc1`.** Before that commit the 64 KiB bulk cell was one cold transfer per invocation. It is now 16 back-to-back 64 KiB transfers on one open connection, reported per transfer (`OperationsPerInvoke = 16`). The handshake and 100-byte cells did not change shape.

This PC, 2026-12-01, tree `dbf4ffcc1`. Windows 11 (10.0.26300.10075), AMD Ryzen 5 7640HS (6 cores, 12 threads), 13.8 GiB RAM, .NET SDK 10.0.404, runtime 10.0.15. BenchmarkDotNet 0.14.0, one warmup, ten iterations, one invocation, one launch, three separate Release process launches (`run1` to `run3`) of the apphost `benchmarks\Titanium.Managed.Benchmarks\bin\Release\net10.0\Titanium.Managed.Benchmarks.exe` with `--filter "*Quic*"`. The runner switched the power plan to High performance for the timed job and the plan read Balanced afterwards. `TITANIUM_QUIC_PLATFORM_LISTENER=1` was set, so every cell has a platform arm and a managed arm in the same file. `TITANIUM_MANAGED_AESGCM`, `TITANIUM_UDP_OFFLOAD` and `TITANIUM_SOAK_SECONDS` were unset.

Each `runN-<cell>.json` is the full exporter output for one class in one run, both arms. Medians below are the median of the three run medians, which is also the p50 (the `Median` column is the 50th percentile). A ratio is the platform time divided by the managed time, so above 1.00 means managed is faster. The p95 column is BenchmarkDotNet's `P95`, also the median of the three runs.

| Cell | Platform median | Managed median | Ratio |
| --- | ---: | ---: | ---: |
| Handshake, loopback | 5.096 ms | 2.711 ms | 1.88 |
| 100-byte exchange, 50 on one stream | 65.34 µs | 53.17 µs | 1.23 |
| 64 KiB, loopback, 8 KiB writes, 16 back-to-back, per transfer | 232.6 µs | 570.1 µs | 0.408 |

The bulk cell in detail, per transfer:

| Arm | Mean (median of runs) | Median (p50) | p95 | Allocated per transfer |
| --- | ---: | ---: | ---: | ---: |
| Platform | 231.8 µs | 232.6 µs | 242.5 µs | 67,910 B |
| Managed | 568.5 µs | 570.1 µs | 598.7 µs | 66,442 B |

Run medians for the bulk cell, platform then managed: 267.2, 232.6, 231.0 µs and 570.1, 575.3, 552.2 µs. The platform's first run is the loose one (mean 269.4 µs, p95 319.1 µs); the other two sit within 1 µs of each other.
