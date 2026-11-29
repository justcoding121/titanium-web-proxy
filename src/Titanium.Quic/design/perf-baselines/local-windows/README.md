This PC, 2026-11-29. Windows 11 (10.0.26300.10075), AMD Ryzen 5 7640HS (6 cores, 12 threads), 13.8 GiB RAM, .NET SDK 10.0.404, runtime 10.0.15. BenchmarkDotNet 0.14.0, one warmup, ten iterations, one invocation, one launch, three separate Release runs (`run1` to `run3`). The runner switched the power plan to High performance for the timed job and the plan was restored to Balanced afterwards.

Each `runN-<cell>.json` is the full exporter output for one class in one run. Medians in this file are the median of the three run medians.

**These cells are managed-only.** This PC must not start a platform `QuicListener`, so `QuicHandshakeBenchmarks`, `QuicSmallFlowBenchmarks`, and `QuicBulkBenchmarks` report only the managed stack here and there is no platform median to divide by. Cell parity for QUIC is computed on linuxmini, where the platform listener is allowed.

| Cell | Managed median | Allocated per operation |
| --- | ---: | ---: |
| Handshake, loopback | 3.878 ms | 171 to 187 KB |
| 100-byte exchange, 50 on one stream | 160.8 µs | 72.5 KB |
| 64 KiB, loopback, 8 KiB writes | 2.692 ms | 334 to 355 KB |

The managed QUIC handshake here is slower than on linuxmini even though both machines have the same CPU model. The linuxmini run pinned the CPU governor to performance for the timed job; this run used the Balanced plan outside the BDN job window. Do not compare the two absolute figures directly.
