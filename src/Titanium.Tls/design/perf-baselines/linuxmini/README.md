linuxmini, 2026-11-29. Ubuntu 26.04.1 LTS, kernel 7.0.0-44-generic, AMD Ryzen 5 7640HS (6 physical cores, 12 logical), 30.8 GB RAM, .NET SDK 10.0.404, runtime 10.0.15. BenchmarkDotNet 0.14.0, one warmup, ten iterations, one invocation, one launch, three separate Release runs (`run1` to `run3`). The CPU governor was set to `performance` before the timed job and restored to `powersave` afterwards, which is where it stays between runs.

Each `runN-<cell>.json` is the full exporter output for one class in one run. Medians in this file are the median of the three run medians. A ratio is the platform median divided by the managed median.

| Cell | Platform median | Managed median | Ratio |
| --- | ---: | ---: | ---: |
| Full handshake, loopback | 1.042 ms | 1.405 ms | 0.74 |
| Full handshake, in-memory | 0.875 ms | 1.276 ms | 0.69 |
| Resumed handshake, loopback | 1.047 ms | 1.296 ms | 0.81 |
| Resumed handshake, in-memory | 0.877 ms | 1.409 ms | 0.62 |
| 256 MiB, loopback, 16 KiB writes | 166.1 ms | 156.2 ms | 1.06 |
| 256 MiB, loopback, 64 KiB writes | 105.6 ms | 155.2 ms | 0.68 |
| 256 MiB, in-memory, 16 KiB writes | 66.16 ms | 55.74 ms | 1.19 |
| 256 MiB, in-memory, 64 KiB writes | 120.2 ms | 55.40 ms | 2.17 |
| 100-byte exchange, loopback | 19.70 µs | 17.36 µs | 1.13 |
| 1 KiB exchange, loopback | 20.08 µs | 18.19 µs | 1.10 |
| 100-byte exchange, in-memory | 11.74 µs | 12.13 µs | 0.97 |
| 1 KiB exchange, in-memory | 12.61 µs | 12.69 µs | 0.99 |

## The two loopback bulk rows and the in-memory 64 KiB row

The platform figure moves between two modes on this machine and the managed figure does not. For 256 MiB at 16 KiB writes the platform medians across the three main runs were 115.4, 166.6, and 166.1 ms, and the first run's ten samples straddle both modes (103 to 165 ms). At 64 KiB writes the platform medians were 100.7, 105.6, and 109.0 ms. Three further bulk-only runs (`4-extra-bulk.json`, `5-extra-bulk.json`, `6-extra-bulk.json`) reproduced the slower mode: 164.7, 166.0, and 165.5 ms at 16 KiB writes, and 97.2, 107.2, and 107.5 ms at 64 KiB writes. The managed medians in those six runs stay at 154 to 157 ms at both write sizes.

The in-memory 64 KiB platform row is the same story with a different pair of modes: 120.2, 120.1, and 121.9 ms in the main runs, against 55.4 to 55.7 ms managed in every run. In-memory 16 KiB is the one write size where the platform is consistently the faster side (66.1 to 66.5 ms against 54.3 to 55.9 ms managed).

A reader should treat the loopback 64 KiB row (0.68) and the in-memory 64 KiB row (2.17) as a pair of unstable platform references rather than as two independent facts about the managed stack. The 16 KiB loopback row at 1.06 and the 16 KiB in-memory row at 1.19 are the two bulk comparisons whose platform side held one mode in all six runs.

The resumed rows are worth a second look before anyone acts on them. The platform's resumed handshake is not faster than its own full handshake on this machine (1.047 ms against 1.042 ms on loopback, 0.877 ms against 0.875 ms in-memory), so the platform half of those cells may not be resuming at all. The managed half does resume: the benchmark throws if `AcceptedResumption` is false.
