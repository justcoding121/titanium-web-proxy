**Shape note, 2026-12-01. The bulk row below is the OLD shape (one cold 64 KiB transfer per invocation). From `dbf4ffcc1` the bulk cell is 16 back-to-back 64 KiB transfers reported per transfer. This folder was not re-measured at `dbf4ffcc1`; never compare a new bulk number with the row below.**

macmini, 2026-11-29. macOS 26.6.2 (25G83), Darwin 25.6.0, Apple M1 (8 cores, 8 logical), 16 GB RAM, .NET SDK 10.0.404, runtime 10.0.15, Arm64. BenchmarkDotNet 0.14.0, one warmup, ten iterations, one invocation, one launch, three separate Release runs.

**These cells are managed-only.** `QuicBenchHarness.PlatformListenerAllowed` is `!OperatingSystem.IsWindows() && TITANIUM_QUIC_PLATFORM_LISTENER == "1"`, and the flag was not set on this machine, so no platform `QuicListener` was started and there is no platform median to divide by. The platform QUIC comparison lives in the `linuxmini` folder, where `libmsquic` is available.

Medians below are the median of the three run medians.

| Cell | Managed median | Allocated per operation |
| --- | ---: | ---: |
| Handshake, loopback | 12.53 ms | 142 to 236 KB |
| 100-byte exchange, 50 on one stream | 184.9 µs | 70.8 KB |
| 64 KiB, loopback, 8 KiB writes | 2.815 ms | 334 KB |

The handshake cell is the widest of the three: 13.58, 12.53, and 10.03 ms across the three runs, with 236, 210, and 142 KB allocated in the same order. The small-flow and bulk cells reproduce to within about 3 percent in both time and allocation. The machine runs a window server and other background work, so treat the handshake row as a coarse figure and do not read a trend into its allocation spread.
