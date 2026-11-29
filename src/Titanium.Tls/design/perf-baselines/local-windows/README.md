This PC, 2026-11-29. Windows 11 (10.0.26300.10075), AMD Ryzen 5 7640HS (6 cores, 12 threads), 13.8 GiB RAM, .NET SDK 10.0.404, runtime 10.0.15. BenchmarkDotNet 0.14.0, one warmup, ten iterations, one invocation, one launch, three separate Release runs (`run1` to `run3`). The runner switched the power plan to High performance for the timed job and the plan was restored to Balanced afterwards.

Each `runN-<cell>.json` is the full exporter output for one class in one run. Medians in this file are the median of the three run medians. A ratio is the platform median divided by the managed median, so above 1.00 means the managed stack is faster.

No platform `QuicListener` is started on this PC, so the `Titanium.Quic` folder here holds managed-only QUIC cells: there is no platform side to divide by, and the three QUIC ratios are not computed on Windows.

| Cell | Platform median | Managed median | Ratio |
| --- | ---: | ---: | ---: |
| Full handshake, loopback | 3.248 ms | 2.878 ms | 1.13 |
| Full handshake, in-memory | 2.389 ms | 2.033 ms | 1.17 |
| Resumed handshake, loopback | 3.227 ms | 1.544 ms | 2.09 |
| Resumed handshake, in-memory | 2.386 ms | 1.481 ms | 1.61 |
| 256 MiB, loopback, 16 KiB writes | 268.9 ms | 270.9 ms | 0.99 |
| 256 MiB, loopback, 64 KiB writes | 271.4 ms | 269.3 ms | 1.01 |
| 256 MiB, in-memory, 16 KiB writes | 79.81 ms | 61.15 ms | 1.31 |
| 256 MiB, in-memory, 64 KiB writes | 79.30 ms | 57.85 ms | 1.37 |
| 100-byte exchange, loopback | 31.77 µs | 28.16 µs | 1.13 |
| 1 KiB exchange, loopback | 32.37 µs | 29.87 µs | 1.08 |
| 100-byte exchange, in-memory | 14.58 µs | 11.60 µs | 1.26 |
| 1 KiB exchange, in-memory | 14.57 µs | 12.41 µs | 1.17 |

The earlier exports in the parent folder (`local-windows-handshake.json`, `-resumed`, `-bulk`, `-small`) are the 2026-11-27 run of the same cells on an older tree. They are kept so a reader can see what moved between that run and this one.

## Managed-only QUIC, this PC

| Cell | Managed median | Allocated |
| --- | ---: | ---: |
| Handshake, loopback | 3.878 ms | 171 to 187 KB |
| 100-byte exchange, 50 on one stream | 160.8 µs | 72.5 KB |
| 64 KiB, loopback, 8 KiB writes | 2.692 ms | 334 to 355 KB |

The managed QUIC handshake is slower here than on linuxmini even though both machines have the same CPU model. This runs on Windows with the Balanced plan restored between runs; linuxmini ran with the governor pinned to performance for the timed job. Do not compare the two absolute figures directly.
