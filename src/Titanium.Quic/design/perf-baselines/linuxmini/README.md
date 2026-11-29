linuxmini, 2026-11-29. Ubuntu 26.04.1 LTS, kernel 7.0.0-44-generic, AMD Ryzen 5 7640HS (6 physical cores, 12 logical), 30.8 GB RAM, .NET SDK 10.0.404, runtime 10.0.15. BenchmarkDotNet 0.14.0, one warmup, ten iterations, one invocation, one launch, three separate Release runs (`run1` to `run3`). The CPU governor was set to `performance` before the timed job and restored to `powersave` afterwards.

The platform half of these cells is `System.Net.Quic` over a `libmsquic` 2.6.4 build extracted under `~/opt/msquic/extract`, reached with `LD_LIBRARY_PATH` and `TITANIUM_QUIC_PLATFORM_LISTENER=1`. It is not a system package. `QuicConnection.IsSupported` is false on this machine until that library is on the loader path.

Each `runN-<cell>.json` is the full exporter output for one class in one run. Medians in this file are the median of the three run medians. A ratio is the platform median divided by the managed median.

| Cell | Platform median | Managed median | Ratio |
| --- | ---: | ---: | ---: |
| Handshake, loopback | 1.536 ms | 2.262 ms | 0.68 |
| 100-byte exchange, 50 on one stream | 38.15 µs | 108.1 µs | 0.35 |
| 64 KiB, loopback, 8 KiB writes | 129.6 µs | 1.820 ms | 0.07 |

The platform bulk cell moved between 112.2, 201.1, and 129.6 µs across the three runs, so its median carries little weight. The managed bulk cell is the stable side at 1.717 to 2.016 ms. Allocation per operation is 66 to 68 KB platform and 354 to 357 KB managed for the bulk cell, 110 to 111 KB against 166 to 169 KB for the handshake, and 66 KB against 71 KB for the small exchange.

The batch-send row that the older `linuxmini.md` in the parent folder records (platform 124.8 µs against managed 12.613 ms, ratio 0.010) came from a tree before D3 and D4. The managed bulk rate here is 6.9 times faster than that row and needs the same `LD_LIBRARY_PATH` platform half to be comparable.
