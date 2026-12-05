Parity work for the managed TLS and QUIC stacks. A direct fix is a cause already identified in the code. A playbook entry is a hypothesis: record it before the change, re-measure, then keep or revert.

The unit and full-test jobs exclude `TestCategory=Perf` until the managed-stack workflow runs that category. Run the guards with `--filter TestCategory=Perf`.

## Parity cells, three operating systems

Re-measurement on 2026-11-29 at `4ddf70612`, after D1 through D4, for the Windows rows. The linuxmini rows were re-measured on the same day at `6f958907b`, after PT1b, PT5a, PT6, PT7, PT8, PQ0, PQ1, and PQ8 (full suite, three runs, `Now`), and their `Before` is the `4ddf70612` run. Three Release BenchmarkDotNet runs per OS, median of the three run medians. A ratio is the platform median divided by the managed median on every cell, including bulk. `PASS` is `>= 1.00`; `PASS (noise)` is `0.98..<1.00` with overlapping 99.9% intervals; anything else is `FAIL`.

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
| Windows | QUIC handshake, loopback | 1.91 | 1.81 | no | `PASS` (2026-12-03 at `0d1bcff01`, `TITANIUM_QUIC_PLATFORM_LISTENER=1`; 4.456 ms platform against 2.458 ms managed) |
| Windows | QUIC 100-byte exchange, 50 on one stream | 1.30 | 1.33 | no | `PASS` (same run: 80.66 µs platform against 60.76 µs managed) |
| Windows | QUIC 64 KiB, loopback, 8 KiB writes | 0.41 | 1.134 | n/a | `PASS` (steady-state job at `65b50ac43`: 220.07 µs platform against 194.06 µs managed; the Step 5 `InvocationCount=1` reading was 0.985) |
| linuxmini | TLS full handshake, loopback | 0.74 | 1.06 | yes | `PASS` |
| linuxmini | TLS full handshake, in-memory | 0.69 | 1.07 | yes | `PASS` |
| linuxmini | TLS resumed handshake, loopback | 0.81 | 1.62 | no | `PASS` |
| linuxmini | TLS resumed handshake, in-memory | 0.62 | 1.89 | no | `PASS` |
| linuxmini | TLS 256 MiB, loopback, 16 KiB writes | 1.06 | 1.08 | yes | `PASS` |
| linuxmini | TLS 256 MiB, loopback, 64 KiB writes | 0.68 | 1.14 | yes | `PASS` |
| linuxmini | TLS 256 MiB, in-memory, 16 KiB writes | 1.19 | 1.14 | no | `PASS` |
| linuxmini | TLS 256 MiB, in-memory, 64 KiB writes | 2.17 | 2.14 | no | `PASS` |
| linuxmini | TLS 100-byte exchange, loopback | 1.13 | 1.11 | yes | `PASS` |
| linuxmini | TLS 1 KiB exchange, loopback | 1.10 | 1.07 | yes | `PASS` |
| linuxmini | TLS 100-byte exchange, in-memory | 0.97 | 0.997 | yes | `PASS (noise)` |
| linuxmini | TLS 1 KiB exchange, in-memory | 0.99 | 1.03 | yes | `PASS` |
| linuxmini | QUIC handshake, loopback | 1.47 | 1.97 | no | `PASS` (2026-12-03 at `0d1bcff01`: 2.482 ms platform against 1.256 ms managed) |
| linuxmini | QUIC 100-byte exchange, 50 on one stream | 1.19 | 1.41 | no | `PASS` (same run: 40.61 µs platform against 28.91 µs managed) |
| linuxmini | QUIC 64 KiB, loopback, 8 KiB writes | 0.45 | 1.156 | n/a | `PASS` (steady-state job at `65b50ac43`: 138.54 µs platform against 119.83 µs managed; the Step 5 `InvocationCount=1` reading was 0.804 and is preserved below) |
| macmini | QUIC handshake, loopback | 0.933 | 1.088 | no | `PASS` (2026-12-03 at `0d1bcff01`: 1.672 ms platform against 1.536 ms managed; the 0.933 was the Step 2 reading) |
| macmini | QUIC 100-byte exchange, 50 on one stream | 1.208 | 1.178 | no | `PASS` (same run: 112.38 µs platform against 94.77 µs managed) |
| macmini | QUIC 64 KiB, loopback, 8 KiB writes | 1.048 | 1.173 | n/a | `PASS` (steady-state job at `65b50ac43`: 382.94 µs platform against 326.34 µs managed; the Step 5 `InvocationCount=1` reading was 1.034) |
| macmini | all TLS cells | — | — | — | no verdict: the .NET 10 platform TLS provider refuses server-side TLS 1.3 (see `macmini platform TLS` and `macmini cross-protocol sanity`) |

The QUIC rows were re-measured on 2026-12-03 at `0d1bcff01` (three launches per OS on three machines, Step 5 below), and the `Before` column for those nine rows holds the figures this file carried until then: Windows bulk 0.41, linuxmini bulk 0.45, macOS bulk 1.048, macOS 100-byte 1.208, macOS handshake 0.933, and the 2026-11-30 readings for the Windows and linuxmini handshake and 100-byte cells. The handshake and 100-byte cells are the Step 5 readings. The three bulk cells are the steady-state remeasurement recorded at `65b50ac43` (Windows 1.134, linuxmini 1.156, macmini 1.173). All nine QUIC cells pass. The Step 5 linuxmini bulk reading of 0.804 is the `InvocationCount=1` job and is preserved in that section; it is the 2 ms iteration, and the steady-state section is the current bulk verdict. The macOS handshake that was the open macOS cell after Step 2 has closed at 1.088. The TLS rows on this page are from the dates stated above and were not re-measured in this unit.

With the three Windows QUIC cells added on 2026-11-30 there were thirty cells that carried a platform reference, twenty-eight passing and two failing (the QUIC 64 KiB bulk on linuxmini and on Windows). **After the steady-state remeasurement recorded at `65b50ac43` there are thirty-three cells that carry a platform reference, and all thirty-three pass.** The count is twelve Windows TLS plus three Windows QUIC, twelve linuxmini TLS plus three linuxmini QUIC, and three macmini QUIC (macmini has no platform TLS cell, for the reason under `macmini platform TLS`). The paragraph that follows is the count from an earlier round and is kept for the history. Of those twenty-seven cells, twenty-six passed and one failed. Two of the twenty-six pass in the noise band: Windows loopback 16 KiB bulk at 0.99 and linuxmini in-memory 100-byte exchange at 0.997, both with overlapping intervals. The failure is the linuxmini QUIC 64 KiB bulk at 0.20 (714 µs managed against 139 µs platform). The QUIC 100-byte exchange, which read 0.95 in the first pass of this round, reads 1.20 after PQ9 (32.0 µs against 38.6 µs). Nine cells failed at the start of this round; eight of them pass now. The linuxmini QUIC rows were re-measured at `1715273f4`, after PQ9 and PQ11 (three runs each, handshake 1.027 ms against 1.527 ms platform).

### What the two linuxmini TLS bulk rows mean

The platform 256 MiB cell on linuxmini moves between two modes and the managed cell does not, so the loopback rows at 16 KiB (1.06) and 64 KiB (0.68) writes are one unstable platform reference rather than two independent results. Across the three main runs and three extra bulk-only runs the platform medians at 16 KiB writes were 115.4, 166.6, 166.1, 164.7, 166.0, and 165.5 ms; the managed medians were 154.9 to 156.8 ms in all six. At 64 KiB writes the platform medians were 100.7, 105.6, 109.0, 97.2, 107.2, and 107.5 ms against 154.5 to 156.8 ms managed. The in-memory 64 KiB row shows the same split (120.2, 120.1, and 121.9 ms platform against 54.1 to 55.8 ms managed), while in-memory 16 KiB is the one bulk size where the platform is consistently faster (66.1 to 66.5 ms against 54.3 to 55.9 ms). Take the 16 KiB rows as the bulk evidence and treat the 64 KiB rows as a reference that needs a longer platform sample before anyone acts on them. The managed loopback 64 KiB row was 155 ms at `4ddf70612` because each 64 KiB write became four system calls; PT5a seals up to four records into one write on a socket stream, and the row now reads 96 ms managed against 110 ms platform (1.14).

### What the linuxmini handshake rows mean

The platform handshake on linuxmini is about 0.87 ms, which is 2.7 times faster than the same cell on this PC (2.39 ms in-memory), while the managed handshake is 1.28 ms against 2.03 ms. The managed win on Windows is therefore a slower platform reference, not a faster managed stack: the managed handshake is 1.9 times faster on linuxmini than on Windows and the platform handshake is 2.7 times faster. The 0.69 to 0.81 ratios were the honest cross-OS verdict at `4ddf70612` and the Windows 1.13 to 1.17 rows should not have been read as evidence that the managed handshake was at parity in general. After PT6 through PT8 the linuxmini managed handshake is 1.15 ms on loopback and 0.91 ms in-memory against 1.21 and 0.98 ms platform (1.06 and 1.07).

The platform's resumed handshake is not faster than its own full handshake on linuxmini (1.047 against 1.042 ms on loopback, 0.877 against 0.875 ms in-memory), so the platform half of the resumed cells may not be resuming at all. The managed half does resume: the benchmark throws if `AcceptedResumption` is false.

### macmini platform TLS

Every platform TLS cell on macmini failed in setup with `PlatformNotSupportedException: The requested security protocol is not supported`, raised from `System.Net.SslProtocolsValidation.ValidateContiguous` when `SslStream` is asked for `SslProtocols.Tls13`. A standalone probe on that machine confirmed the platform stack cannot complete TLS 1.3 at all, including against an OpenSSL 3.5.9 `s_server -tls1_3`; it negotiates TLS 1.2 when neither side forces 1.3. The managed stack speaks only TLS 1.3, so a TLS 1.2 platform cell would not be a peer. The platform TLS comparison stays on Windows and linuxmini.

### macmini cross-protocol sanity

This is one sanity check of the Mac data path, not a parity cell, and it carries no verdict. On macmini the platform stack cannot complete TLS 1.3 (see above), so the two arms cannot run the same protocol version. The platform arm is `SslStream` with `SslProtocols.Tls12` on both sides; the managed arm is `Titanium.Tls.TlsStream` with `SslProtocols.Tls13` on both sides. `TlsStream` still speaks TLS 1.3 only, and the official benchmark cells are unchanged and still ask both stacks for `Tls13`. `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` was unset for every run, and nothing was installed.

Machine: Apple M1 (8 cores), 16 GB, macOS 26.6.2 (25G83), .NET SDK 10.0.404, runtime 10.0.15, Arm64. Three Release runs of `probe crossproto` on a freshly built tree at `87367eb8b`, ten iterations per cell per run, median of the three run medians. Each handshake iteration opens 20 connections and each exchange iteration performs 50 round trips. Bulk is 256 MiB over loopback in 16 KiB writes. Resumed handshakes are skipped because the two resumption mechanisms are not the same. The helper drives the same `TlsBenchHarness` transports and certificate as the official cells but is its own in-process loop rather than a BenchmarkDotNet job, so these absolute times are comparable within this check and not one-for-one with the BenchmarkDotNet rows in `perf-baselines/macmini`.

Negotiated on both ends in all three runs: platform arm TLS 1.2 with `TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384`, managed arm TLS 1.3 with `TLS_AES_128_GCM_SHA256`.

Ratio is platform divided by managed, the same direction as every other TLS row in this file.

| Cell | Platform TLS 1.2 | Managed TLS 1.3 | Ratio |
| --- | ---: | ---: | ---: |
| Full handshake, loopback | 10.74 ms | 8.27 ms | 1.30 |
| Full handshake, in-memory | 16.88 ms | 11.60 ms | 1.45 |
| 256 MiB, loopback, 16 KiB writes | 137.6 ms | 180.0 ms | 0.76 |
| 100-byte exchange, loopback | 25.70 µs | 37.44 µs | 0.69 |
| 1 KiB exchange, loopback | 26.94 µs | 38.55 µs | 0.70 |

The three runs agree closely on every managed row except the in-memory handshake. Managed loopback handshakes were 8.266, 8.357, and 8.273 ms. Managed in-memory handshakes were 11.509, 11.600, and 12.520 ms, and the platform in-memory handshakes were 17.296, 16.394, and 16.877 ms. Managed bulk was 180.02, 178.83, and 179.98 ms against platform 137.56, 138.51, and 137.35 ms. The platform 100-byte exchange was 25.70, 25.73, and 25.65 µs against managed 38.75, 37.44, and 37.33 µs, and the 1 KiB exchange 27.19, 26.94, and 26.88 µs against 38.44, 38.55, and 38.74 µs.

Read the handshake rows with the round-trip count in mind: TLS 1.3 finishes a full handshake in one fewer round trip than TLS 1.2, so the 1.30 and 1.45 rows are what the protocol difference predicts and are not a statement about the two implementations. The bulk and small-exchange rows are the part of this table that says something about the Mac data path. The managed bulk row moves 256 MiB at about 1.4 GiB/s and sits 15% behind the managed linuxmini row at the same 16 KiB write size (155 to 157 ms there, before the platform reference on that machine is considered). The two exchange rows cost the managed arm about 11 to 12 µs more per round trip than the platform arm, which is the same order as the per-record cost the managed stack shows on the other two machines. None of the five rows is far enough from the platform arm to suggest the Mac data path is behaving differently from the Windows and linuxmini paths.

### Where the remaining gap is

Findings from this round. A BenchmarkDotNet cell here is one warm-up and ten short invocations, so code that runs for the first 0.3 s of a fresh process runs in tier-0; the field arithmetic needed `AggressiveOptimization` (PT6) before any change to it could show. `Math.BigMul(a, b, out low)` forces the low half through a stack slot, and replacing it in the field product (PT8) cut the managed handshake by 8% to 12% on its own. The QUIC cost that grew with the age of a connection was the sent-number set (PQ0), and a datagram's header-protection mask was one OpenSSL cipher context per packet (PQ8). The in-memory pipe of the TLS bulk cell is 32 KiB, so write batching helps only a socket stream (PT5a).

The managed QUIC gaps on linuxmini were handshake 0.68, small 0.35, and bulk 0.07. Across D3 and D4 the handshake went from 0.355 to 0.68 and the bulk cell from 0.012 to 0.07, and managed bulk still allocates about 355 KB per 64 KiB against 68 KB platform. The small cell moved the wrong way between the D3 run (0.434) and this one (0.35). The linuxmini TLS gap was the handshake, at 0.69 to 0.81, plus the loopback 64 KiB bulk at 0.68 and the in-memory 100-byte exchange at 0.97; all of them pass now, and so does the QUIC handshake (1.46).

What is left is the QUIC bulk. The small exchange was held back by tier-0 code (PQ9): a cell that runs for about 30 ms after setup measures the first few hundred calls, and `AggressiveOptimization` on the datagram path took it from 0.88 to 1.30 in a same-session pair. The bulk cell is about 56 datagrams per 64 KiB, each costing a `recvfrom`, a thread-pool wake, and a share of an ACK send, at about 10 µs per datagram in the listener's receive loop against about 3 µs for the platform stack. PQ10 (hold the ACKs for a burst) made it 34% slower and was reverted, and PQ11 (64 KiB of application data in flight instead of 16 KiB) moved it from about 739 to 714 µs in BenchmarkDotNet and from about 658 to 565 µs in the long-running probe, so the transfer is no longer ACK-clocked and what remains is the serial per-datagram cost of the receive loop. Closing a 4x gap needs a receive path that drains many datagrams per wake and a connection that does not hop threads per datagram, which is a redesign of the receive loop and not a tuning entry. The entries that reached these numbers are PT1b, PT5a, PT6, PT7, PT8, PQ0, PQ1, PQ8, PQ9, and PQ11; PQ4 and PQ10 were tried and reverted.

## macOS QUIC platform arm

Measurement only. No benchmark cell ran in this unit, no product code changed, and `TlsStream` was not touched.

Machine: Apple M1 (8 cores), 16 GB, macOS 26.6.2 (25G83), Arm64. Two .NET installs are present side by side: Homebrew `dotnet@10` 10.0.404 with runtime 10.0.15 at `/opt/homebrew/opt/dotnet@10/libexec`, and `~/.dotnet` with SDKs 10.0.202 and 10.0.404 and runtimes 10.0.6 and 10.0.15. There is no `/usr/local/share/dotnet`, and `dotnet` is not on the non-interactive SSH `PATH`, so every command below names an absolute path.

### libmsquic

`/opt/homebrew/bin/brew info libmsquic` reports stable 2.6.4, bottled, MIT, requiring `openssl@4`. It was installed with `/opt/homebrew/bin/brew install libmsquic`; that was the only thing installed. The dylib is at `/opt/homebrew/opt/libmsquic/lib/libmsquic.2.6.4.dylib` (390512 bytes, `Mach-O 64-bit dynamically linked shared library arm64`), reachable as `/opt/homebrew/lib/libmsquic.dylib` through the Cellar symlink that Homebrew placed in its already-linked prefix. It links `/opt/homebrew/opt/openssl@4/lib/libssl.4.dylib` and `libcrypto.4.dylib`, which is the OpenSSL that backs the TLS 1.3 record protection inside QUIC. `~/.zshrc` was not changed, and `DOTNET_ROOT` there still points at Homebrew `dotnet@10` for the dependent tooling.

### The probe

A Release console probe in `/tmp/macprobe` (never in the repo, deleted after the run), built with `/opt/homebrew/opt/dotnet@10/bin/dotnet build -c Release` and run on runtime 10.0.15.

The first attempt is worth recording because it is the whole finding. With the dylib installed and nothing else set, `QuicListener.IsSupported` was still `False`:

```
runtime=10.0.15
arch=Arm64
os=macOS 26.6.2
QuicListener.IsSupported=False
QuicConnection.IsSupported=False
MsQuicApi.Version=<null>
MsQuicApi.MsQuicLibraryVersion=unknown
MsQuicApi.NotSupportedReason=Unable to load MsQuic library version '2'.
dlopen(libmsquic.dylib)=False
dlopen(/opt/homebrew/lib/libmsquic.dylib)=True
  MsQuicOpenVersion=0x1077ff298
```

So the library was fine and the name lookup was not. `System.Net.Quic` calls `dlopen("libmsquic.dylib")` by bare name, and dyld does not search Homebrew's prefix for a bare name: the same process loaded `/opt/homebrew/lib/libmsquic.dylib` successfully in the same run. Three things were ruled out. It is not a version problem: the runtime's own `s_minMsQuicVersion` is 2.2.2 and the installed library answers `MsQuicOpenVersion(2)` with status 0, and rejects only versions 1 and 3 with `QUIC_STATUS_BAD_VERSION` (102). It is not architecture: both are arm64. It is not app-local loading: copying the dylib next to the app and turning on `System.Net.Quic.AppLocalMsQuic` (via `runtimeconfig.json` or `DOTNET_SYSTEM_NET_QUIC_APPLOCALMSQUIC=1`) both left `IsSupported` false, and the switch was confirmed to be read (`appcontext_AppLocalMsQuic=True`). Nothing wrote a dyld search path, and no profile was edited.

The path that works is a dyld search path for the process. With `DYLD_LIBRARY_PATH=/opt/homebrew/lib` set on a **native** host binary, everything resolves:

```
runtime=10.0.15
arch=Arm64
os=macOS 26.6.2
QuicListener.IsSupported=True
QuicConnection.IsSupported=True
MsQuicApi.Version=2.6.4.0
MsQuicApi.MsQuicLibraryVersion=libmsquic.dylib 2.6.4.0 (Unknown)
MsQuicApi.NotSupportedReason=<null>
MsQuicApi.UsesSChannelBackend=False
dlopen(libmsquic.dylib)=True
dlopen(/opt/homebrew/lib/libmsquic.dylib)=True
listener_bound=127.0.0.1:65137
```

`DYLD_FALLBACK_LIBRARY_PATH=/opt/homebrew/lib` works identically (bound port 58071), and so does the real host at `/opt/homebrew/opt/dotnet@10/libexec/dotnet` (bound port 50390). One trap sits in the way: `/opt/homebrew/opt/dotnet@10/bin/dotnet` is a `/bin/bash` wrapper, and SIP strips `DYLD_*` when it launches a child, so that wrapper reports `env_DYLD_LIBRARY_PATH=<unset>` and `IsSupported` stays `False` even with the variable set. Any future QUIC run on macmini has to use the apphost or `libexec/dotnet` directly, not the Homebrew shim.

`QuicListener.IsSupported` is true in a Release probe on runtime 10.0.15 with libmsquic 2.6.4 once a dyld search path reaches `/opt/homebrew/lib`, and only then.

QUIC on macOS is TLS 1.3 underneath: RFC 9001 pins QUIC to TLS 1.3, and this libmsquic build does its key exchange and record protection through OpenSSL 4. The macOS QUIC platform arm is therefore a same-protocol TLS 1.3 against TLS 1.3 comparison, and it carries no cross-protocol label, exactly like the Windows and Linux arms. It needs `TITANIUM_QUIC_PLATFORM_LISTENER=1` like the other two.

### The server-side TLS 1.3 probe

Whether macOS TLS is a same-protocol 1.3 comparison or the labelled 1.2 fallback depends on the server, because the benchmark platform arm is server-side. A second `/tmp` probe (also deleted) listens on a loopback ephemeral port, serves with `AuthenticateAsServerAsync` and `SslServerAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls13 }` over a self-signed P-256 certificate, and pairs it with a client `SslStream` asking for the same. It was compiled once and run under both installed runtimes, with `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` unset and set to `1`. The flag exists only inside this probe; it is never a parity setting and was not set for any benchmark run.

Controls first, so the result is known to be about TLS 1.3 and not about the harness. With both sides on `Tls12` the pair completes on both runtimes with the flag unset, on both ends, negotiating `Tls12 / TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384`. With the server left on its platform default (`SslProtocols.None`) and the client offering both protocols, the server also completes, again at `Tls12 / TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384`, on both runtimes and in both flag states. The server side never reaches 1.3 in any configuration tried.

| Runtime | Flag | Server result | Client result |
| --- | --- | --- | --- |
| 10.0.15 | unset | `IOException`: Received an unexpected EOF or 0 bytes from the transport stream | `AuthenticationException` wrapping `PlatformNotSupportedException`: The requested security protocol is not supported |
| 10.0.15 | `1` | `AuthenticationException` wrapping `PlatformNotSupportedException`: The requested security protocol is not supported | `AuthenticationException` wrapping `Interop+NetworkFramework+NetworkFrameworkException`: Network Framework error -9836 in domain TLS |
| 10.0.6 | unset | `IOException`: Received an unexpected EOF or 0 bytes from the transport stream | `AuthenticationException` wrapping `PlatformNotSupportedException`: The requested security protocol is not supported |
| 10.0.6 | `1` | `AuthenticationException` wrapping `PlatformNotSupportedException`: The requested security protocol is not supported | `AuthenticationException` wrapping `Interop+NetworkFramework+NetworkFrameworkException`: Network Framework error -9836 in domain TLS |

The two runtimes are identical to the exception type and the message, so this is not a runtime-patch regression or a fix. The stack says why the flag cannot help the server: the failure is raised in `System.Net.SslProtocolsValidation.ValidateContiguous`, called from `System.Net.SafeDeleteSslContext.SetProtocols` on the AppleCrypto `SslStreamPal` path. The flag only redirects the client, which moves to `SafeDeleteNwContext` on Network Framework. That is the asymmetry the earlier probe saw, and it is a platform-stack ceiling rather than a configuration miss. Two extra runs confirm the direction: a server on `Tls12 | Tls13` with a `Tls13`-only client fails on both sides (`Interop+AppleCrypto+SslException: Cipher Suite negotiation failure` at the server), and a `Tls13`-only client against a local OpenSSL 4.1.0 `s_server -tls1_3` completes with the flag set (`Tls13 / TLS_AES_256_GCM_SHA384`) and throws `PlatformNotSupportedException` with it unset.

**Branch: the 1.2 fallback applies.** No server `SslStream` on macmini completes TLS 1.3, on either installed runtime, with or without the flag, so macOS TLS keeps the TLS 1.2 comparison as its documented fallback. Every macOS TLS row must be labelled "managed TLS 1.3 vs platform TLS 1.2", handshake wins must be called round-trip arithmetic rather than implementation wins (TLS 1.3 finishes a full handshake in one fewer round trip than 1.2, which is what the 1.30 loopback and 1.45 in-memory handshake ratios in the cross-protocol section are), and bulk and small-exchange losses must be recorded as `FAIL`. The 1.2 table is not redundant, and no row may claim a same-protocol macOS TLS comparison.

### macOS QUIC cells against the platform arm

Measurement only. No product code changed, no benchmark cell, config, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` changed, no test changed, and `TlsStream` and `Titanium.Quic` were not touched.

**Method.** macmini, tree `84d55c000` on `feat/managed-tls-quic-stack`, and re-measured at `2abb109e2` on the same branch for the current table below. Apple M1 (8 cores, 8 logical), 16 GB RAM, macOS 26.6.2 (25G83), Darwin 25.6.0, Arm64. .NET SDK 10.0.404, runtime 10.0.15, `Arm64 RyuJIT AdvSIMD`; the benchmark child the harness spawned reported `HardwareIntrinsics=AdvSIMD,AES,CRC32,DP,RDM,SHA1,SHA256`, concurrent workstation GC. BenchmarkDotNet 0.14.0. The platform arm is `System.Net.Quic` over libmsquic 2.6.4 from Homebrew, the dylib at `/opt/homebrew/opt/libmsquic/lib/libmsquic.2.6.4.dylib` (390512 bytes, arm64) resolved through the linked `/opt/homebrew/lib/libmsquic.dylib`; it links `/opt/homebrew/opt/openssl@4/lib/libssl.4.dylib` and `libcrypto.4.dylib`, so QUIC's TLS 1.3 record protection runs through OpenSSL 4. Both peers are in one process, every socket is a loopback ephemeral port, and the harness refuses the well-known ports.

`System.Net.Quic` dlopens `libmsquic.dylib` by bare name and dyld does not search the Homebrew prefix for a bare name, so `QuicListener.IsSupported` is `False` on this machine unless a dyld search path reaches `/opt/homebrew/lib` in the host process. **`DYLD_LIBRARY_PATH=/opt/homebrew/lib` was set for each measurement launch and only for that launch.** It is not in any shell profile, `~/.zshrc` and `~/.zprofile` were not changed, it was not exported globally, and it is not a repo change; every launch was a plain `ssh` invocation that set the variable on the command that ran the benchmark and nothing else. `/opt/homebrew/opt/dotnet@10/bin/dotnet` cannot be used for this: it is a `/bin/bash` wrapper and SIP strips `DYLD_*` when it launches its child, so it reports `IsSupported=False` even with the variable set. The launches therefore ran the native host `~/.dotnet/dotnet` against the built benchmark image with `~/.dotnet` also on `PATH`, which is the shape the harness itself used for every child (`// Execute: dotnet ... --benchmarkName ...`). That is the apphost-equivalent path the earlier note on this page asked for.

**`QuicListener.IsSupported` was verified true in exactly that process shape before any cell was trusted**, and printed once: a native `dotnet` host running a managed dll under the same environment printed `QuicListener.IsSupported=True`, `QuicConnection.IsSupported=True`, `MsQuicApi.Version=2.6.4.0`, `MsQuicApi.MsQuicLibraryVersion=libmsquic.dylib 2.6.4.0 (Unknown)`, `MsQuicApi.NotSupportedReason=<null>`, `dlopen(libmsquic.dylib)=True`, and then bound a listener on a loopback ephemeral port. The same probe without the variable printed `IsSupported=False`, `NotSupportedReason=Unable to load MsQuic library version '2'`, `dlopen(libmsquic.dylib)=False` and `dlopen(/opt/homebrew/lib/libmsquic.dylib)=True`, which is the finding already recorded above and rules out a wiring mistake in this run.

Three separate BenchmarkDotNet process launches of `--filter '*QuicHandshakeBenchmarks*' '*QuicSmallFlowBenchmarks*' '*QuicBulkBenchmarks*'`, Release, `TITANIUM_QUIC_PLATFORM_LISTENER=1` for the platform arm, and every figure below is the median of the three run medians. `TITANIUM_MANAGED_AESGCM`, `TITANIUM_UDP_OFFLOAD` and `TITANIUM_SOAK_SECONDS` were unset, so the managed arm carried the shipped macOS default, which `probe gcm-micro` confirmed as the platform `System.Security.Cryptography.AesGcm` (`policy-enabled=False`); `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` was unset. `TlsBenchmarkConfig` is unchanged (1 warm-up, 10 iterations, `InvocationCount=1`, `UnrollFactor=1`, `LaunchCount=1`). The handshake cell is 5 handshakes per invocation and the 100-byte cell is 50 echoes per invocation; the bulk cell is 16 back-to-back 64 KiB transfers on one warm connection with `OperationsPerInvoke = 16`, reported per transfer. This is a same-protocol TLS 1.3 against TLS 1.3 comparison (RFC 9001 pins QUIC to TLS 1.3 and this libmsquic does its key exchange and record protection through OpenSSL 4), so no cross-protocol label is attached. A ratio is the platform median divided by the managed median on every cell, including bulk, exactly as stated at the top of this file: it is managed throughput over platform throughput, or `managed/platform`, which is the direction the parity definition names. The reciprocal (managed time over platform time) is quoted alongside where it helps, and on bulk it is 1.94.

**Current table, at `2abb109e2`.** This is the coherent three-cell measurement at current HEAD, and it replaces the stale rows below it. Two product fixes landed between the first measurement and this one and each moved one cell; both were measured in their own units at the time, and this is the first run that puts all three cells on one tree again. The first-measurement figures are kept in the `before the two fixes` column so the history travels with the numbers instead of being contradicted by them.

| Cell | Arm | Mean (median of runs) | Median (p50) | p95 | Allocated per operation |
| --- | --- | ---: | ---: | ---: | ---: |
| Full handshake, loopback | Platform | 1.664 ms | 1.660 ms | 1690 µs | 116.97 KB |
| Full handshake, loopback | Managed | 1.654 ms | 1.647 ms | 1688 µs | 205.35 KB |
| 100-byte exchange, 50 on one stream | Platform | 115.0 µs | 114.3 µs | 123.0 µs | 65.07 KB |
| 100-byte exchange, 50 on one stream | Managed | 114.4 µs | 114.1 µs | 118.5 µs | 64.91 KB |
| 64 KiB bulk, 16 back-to-back, per transfer | Platform | 481.7 µs | 483.2 µs | 514.8 µs | 66.23 KB |
| 64 KiB bulk, 16 back-to-back, per transfer | Managed | 938.1 µs | 938.2 µs | 964.2 µs | 75.08 KB |

| Cell | Platform median | Managed median | Ratio now | Before the two fixes | Bar | Verdict |
| --- | ---: | ---: | ---: | ---: | --- | --- |
| Full handshake, loopback | 1.660 ms | 1.647 ms | **1.008** | 0.144 | at least 1.00 | **pass** |
| 100-byte exchange, 50 on one stream | 114.3 µs | 114.1 µs | **1.002** | 0.994 | at least 1.00 | **pass** (level to 0.2 µs, inside the 0.98 to 1.00 noise band) |
| 64 KiB bulk, per transfer | 483.2 µs | 938.2 µs | **0.515** | 0.383 | at least 0.98 | **fail** |

The ratio is the same parity figure used everywhere in this file: the platform median divided by the managed median, which is managed throughput over platform throughput, so above 1.00 the managed stack is at least as fast. That is the `managed/platform` direction the parity definition names for bulk; the reciprocal (time managed over time platform) is 1.94 on the bulk cell, and 2.61 was the reciprocal of the first measurement's 0.383. **Which commits moved which cell.** `8e3c90794` (the macOS path-MTU search) is the only commit that moved bulk: it took the managed bulk from 1,213.9 to about 936 µs and the ratio from 0.373 to 0.464, with datagrams per 64 KiB transfer from 96.5 to 72.4. `cb282f022` (in-process ECDSA signing instead of keychain-backed) is the only commit that moved the handshake: the keychain key cost 5.75 ms per signature, so the managed handshake fell from about 10,074 µs to about 1,641 µs and the ratio from 0.164 to 1.011. Neither commit moves the 100-byte cell, which is why its three readings (0.994, 1.033, 1.002) sit inside the same band.
**Run medians in launch order.** Handshake, platform 1.674, 1.659, 1.660 ms and managed 1.647, 1.651, 1.639 ms, per-launch ratios 1.016, 1.005, 1.013: the managed handshake is now both fast and tight, and its 99.9% half-interval is about 0.03 ms around a 1.65 ms mean, where the first measurement's was 2.3 to 3.2 ms around 11.2 ms. 100-byte, platform 114.3, 115.1, 111.0 µs and managed 113.4, 114.1, 114.6 µs, per-launch ratios 1.008, 1.009, 0.969, so the cell is level to about 1 µs and the one launch under 1.00 (0.969) is the platform arm's fast reading, not a managed regression. Bulk, platform 503.6, 455.8, 483.2 µs and managed 938.2, 930.9, 950.0 µs, per-launch ratios 0.537, 0.490, 0.509; the managed side is tight across the three launches (all three within 19 µs) while the platform arm spans 455.8 to 503.6 µs, so as before the bulk ratio's spread is the platform's.

**Allocation.** Parity does not hold on bulk (75.08 KB managed against 66.23 KB platform, about 8.9 KB above, down from 12.5 KB). About 64 KB of each bulk figure is the harness's own 65,536-byte read buffer, so the stack's own share per 64 KiB transfer is roughly 11 KB managed against 2.2 KB platform. The handshake allocates 205.35 KB managed against 116.97 KB, which is a run-to-run variable column (183.79 to 210.13 KB across the three launches) and is not a gate. The 100-byte cell is level (64.91 against 65.07 KB).

**Counts, per arm, bulk cell** (`probe quic-cell`, counters on for the managed arm, and a `tcpdump` capture of `lo0` over the same probe run as the independent second source). Managed **72.4** datagrams sent and 72.4 received per transfer against platform **57.7 / 57.7**, which agrees with the probe's own counters (72.4 listener-plus-client, 72.5 send syscalls) and with the capture (72.5 including the warm-up transfers). ACK-only datagrams per transfer are **24.2 managed against 9.7 platform**, and connection failures are **0**: all three launches ran all six benchmarks, exited 0, and reported no failed benchmark. The managed data datagrams are **at the path ceiling**: the capture shows the largest datagrams on the managed arm at **1476 bytes of UDP payload** (the `ProbeCeiling`) carrying 40.0 per transfer, against the platform's 1472 carrying 40.0, so the managed arm is not sending small datagrams and the path-MTU search from `8e3c90794` is live at HEAD. Per handshake the counts are 11.02 datagrams managed against 8.01 platform, 5.01 of them ACK-only managed; per 100-byte exchange both arms are 2.07, so the short cell is one datagram each way plus half a datagram of acknowledgement, as expected on one stream with no delay.

`DYLD_LIBRARY_PATH=/opt/homebrew/lib` is a **per-run environment requirement on this machine, not a setting**: `System.Net.Quic` dlopens `libmsquic.dylib` by bare name, dyld does not search the Homebrew prefix for a bare name, and nothing resolves `IsSupported` until a search path reaches that directory in the very process that hosts the benchmark. It was set on each launch and only on that launch; it is not in `~/.zshrc` or `~/.zprofile`, not exported globally, and not a repo change. `/opt/homebrew/opt/dotnet@10/bin/dotnet` cannot host the run (it is a `/bin/bash` wrapper and SIP strips `DYLD_*` from its child, so it reports `IsSupported=False` even with the variable set); the launches used `~/.dotnet/dotnet`, the apphost-equivalent host. In exactly that shape the probe printed `QuicListener.IsSupported=True`, `MsQuicApi.Version=2.6.4.0`, `MsQuicApi.MsQuicLibraryVersion=libmsquic.dylib 2.6.4.0 (Unknown)` and `NotSupportedReason=<null>`, then bound a loopback ephemeral port; the same host without the variable printed `IsSupported=False` and `Unable to load MsQuic library version '2'`. Read any macOS QUIC figure that does not carry that guarantee as unverified.

<details>
<summary>First measurement at `84d55c000`, before the two fixes (superseded, kept for history)</summary>

| Cell | Arm | Mean (median of runs) | Median (p50) | p95 | Allocated per operation |
| --- | --- | ---: | ---: | ---: | ---: |
| Full handshake, loopback | Platform | 1641.5 µs | 1654.4 µs | 1689 µs | 116.97 KB |
| Full handshake, loopback | Managed | 11032.3 µs | 11460.0 µs | 13412 µs | 133.69 KB |
| 100-byte exchange, 50 on one stream | Platform | 113.1 µs | 112.8 µs | 117.1 µs | 65.07 KB |
| 100-byte exchange, 50 on one stream | Managed | 116.8 µs | 113.5 µs | 123.9 µs | 64.91 KB |
| 64 KiB bulk, 16 back-to-back, per transfer | Platform | 461.2 µs | 465.1 µs | 515.5 µs | 66.27 KB |
| 64 KiB bulk, 16 back-to-back, per transfer | Managed | 1225.5 µs | 1213.9 µs | 1256.9 µs | 78.78 KB |

| Cell | Platform median | Managed median | Ratio | Bar | Verdict |
| --- | ---: | ---: | ---: | --- | --- |
| Full handshake, loopback | 1654.4 µs | 11460.0 µs | **0.144** | at least 1.00 | **fail** |
| 100-byte exchange, 50 on one stream | 112.8 µs | 113.5 µs | **0.994** | at least 1.00 | **fail** (inside the 0.98 to 1.00 noise band, intervals overlap) |
| 64 KiB bulk, per transfer | 465.1 µs | 1213.9 µs | **0.383** | at least 0.98 | **fail** |

Run medians in launch order. Handshake, platform 1654.4, 1607.1, 1675.9 µs and managed 10972.9, 11460.0, 11791.5 µs, per-launch ratios 0.151, 0.140, 0.142; the managed handshake is the widest cell on this machine (99.9% half-intervals of 2.3 to 3.2 ms around a mean of 11.2 ms, and the three launch medians span 10972.9 to 11791.5 µs). 100-byte, platform 114.70, 112.78, 112.84 µs and managed 118.69, 113.48, 113.21 µs, per-launch ratios 0.966, 0.994, 0.997, so the two arms are level to within about 2 µs and the cell sits in the noise band rather than behind it. Bulk, platform 507.4, 465.1, 447.4 µs and managed 1219.97, 1213.86, 1211.18 µs, per-launch ratios 0.416, 0.383, 0.369; the managed side is tight across the three launches (all three within 9 µs) while the platform side is the loose one here (447.4 to 507.4 µs), so the ratio's spread is the platform's, not the managed arm's.

</details>

**What moved and what did not, against that first table.** The **handshake moved 7x** (0.144 to 1.008): `cb282f022` removed a 5.75 ms keychain signature from every handshake, and the cell that cost 11,460 µs now costs 1,647 µs. The **bulk cell moved by a third of a ratio point** (0.383 to 0.515) and its managed time fell 22.7% (1,213.9 to 938.2 µs), which is the `8e3c90794` path-MTU fix: datagrams per transfer from 96.5 to 72.4 and the datagram size up to the 1476 ceiling. **Read that bulk rise with care, because most of the part after the fix is not the managed arm.** The managed bulk has been flat since the fix — 936.2 µs in the MTU unit, 931.9 in the signature unit, 938.2 here, a 0.7% spread — while the platform reference read 434.7, then 440.5, then 483.2 µs. Holding the managed arm at 938.2 µs, the platform reading alone accounts for the whole 0.464 to 0.515 movement (0.464 at the MTU unit's platform figure, 0.515 at this one; 0.463 if the platform had stayed where it was). So the honest statement is that the bulk cell's real gain was delivered by `8e3c90794` (0.373 to 0.464) and this session's 0.515 is that same managed code measured against a platform arm that ran 3.9% slower than in the first table. The **100-byte cell did not move** (0.994 to 1.002, a 0.2 µs difference): neither fix can reach it, because the path-MTU search waits for a handshake and 32 KiB of data while this cell moves 5 KB per invocation, and the signature is a handshake-only cost. It stays inside the noise band and is now nominally above 1.00.

**No suspected defect.** The two stop conditions for this unit are clean: the managed datagram size is at the path ceiling (1476 payload, above the platform's 1472), and no cell is worse than about 0.5 (1.008, 1.002, 0.515). The one cell below its bar is bulk at 0.515, which is the known F5b receive-path shortfall and not a new finding: it is caused by the 24.2 ACK-only datagrams per transfer this arm cannot batch, against the platform's 9.7, and it is *better* than the 0.383 it replaced rather than worse. This is a same-protocol TLS 1.3 against TLS 1.3 comparison (RFC 9001 pins QUIC to TLS 1.3; this libmsquic does key exchange and record protection through OpenSSL 4), so no cross-protocol label applies to any row.

**The analysis below is the first measurement's, at `84d55c000`, before the two fixes — read it as history.** Every figure in it is superseded by the current table above: the 96.5 datagrams per transfer, the 0.383 bulk ratio, the 0.144 handshake ratio and the "worst of the three machines" reading of the short cells all describe the tree as it stood then. The 96.5 fell to 72.4 at `8e3c90794`, the bulk ratio stands at 0.515, and the handshake ratio stands at 1.008 and passes, so nothing here should be quoted as the current state. It is kept because the reasoning about the receive path, and the fact that the counts were taken at all, is what produced the two fixes.

Allocation per operation is the MemoryDiagnoser `Allocated` column, managed bytes on the benchmark thread, so about 64 KB of each bulk figure is the harness's own 65,536-byte read buffer: the stack's own share per 64 KiB transfer is roughly 14.8 KB managed against 2.3 KB platform. Allocation parity does not hold on this cell (78.78 KB against 66.27 KB, about 12.5 KB above). On the handshake the managed arm allocates 133.69 KB against 116.97 KB, and on the 100-byte exchange it is level or slightly below (64.91 against 65.07 KB). A ratio here is a time comparison; allocation is recorded alongside and is not a gate in this unit.

**Datagrams per transfer for the bulk cell**, from `probe quic-cell` on the same tree and build (8 s after 20 warm-up operations, one 64 KiB transfer per operation, the counters enabled on the managed arm). The system-wide IPv4 UDP counters per transfer read **96.5 datagrams sent and 96.5 received on the managed arm against 57.7 each way on the platform arm**, and the platform interface mean packet was 1203 bytes. The managed stack's own counters split that 96.5 into 64.2 datagrams received by the listener and 32.4 by the client, with 32.2 of them ACK-only, 96.5 send syscalls and 2.2 listener wakes per transfer. The managed loopback-interface byte counter went negative in this window (the interface statistics are not monotonic across the read), so the byte total is not quoted; the datagram counts and the mean packet size are. The listener's own 64.2 datagrams per transfer is the same count the linuxmini probe records (64.2 there too), so the data path puts the same number of data datagrams on the wire on both machines; what differs is the client side and the acknowledgements, 32.4 client datagrams of which 32.2 are ACK-only here against 4.5 client wakes and 4.3 ACK-only datagrams on linuxmini. macOS has no batch receive and no segmented send (`Titanium.Quic.UdpOffload` is Linux-only), so its listener takes the datagrams one at a time in 2.2 wakes per transfer where linuxmini batches them, which is the first thing to profile when this cell is taken up again.

**The macOS bulk is far from the other two machines, and that is the finding.** macOS bulk reads **0.383** where Windows reads about 0.49 after the path-MTU fix (the expected figure recorded in the F3 section, not re-measured there) and linuxmini reads **0.770**. That is a factor of two between the fastest and the slowest machine on the same cell, and macOS is not merely the slowest by a little: it is 22% below Windows and half of linuxmini, with the managed arm at 1213.9 µs per 64 KiB against 465.1 µs platform. The two short cells point the same way rather than in a different direction: macOS handshake is **0.144** against 1.91 on Windows and 1.47 on linuxmini, and macOS 100-byte is **0.994** against 1.30 and 1.19. So all three macOS cells are the worst of the three machines, and the gap widens as the cell gets heavier.

Three machines disagreeing this widely is a signal about the design, not a per-OS quirk that can be tuned away per machine. The instruction for this unit was to say that plainly and stop, so that is what is recorded here: **no optimisation is proposed, none was attempted, and no candidate was started.** The numbers above are the measurement and nothing follows from them in this unit. The one thing that should travel with them is the scope: the macOS arm runs the portable receive path with no batch receive or segmented send, it puts 96.5 datagrams on the wire per transfer against linuxmini's 68.6 (the same 64.2 data datagrams, with the difference in acknowledgements), and its handshake is 6.9 times the platform's on a machine where the managed handshake itself costs about ten times what the same managed code costs on linuxmini (11.5 ms here against 1.18 ms recorded there), so the managed stack's own per-handshake cost dominates every cell here before any per-datagram work is reached. Whether that is one cause or several is a question for a later unit with a profile in hand, and it must be answered across all three machines at once, not per OS.

#### macOS path-MTU search (datapath change, fingerprint-neutral)

**Label: datapath, fingerprint-neutral.** Product commit `8e3c90794`. The record above ended on the counts, and this unit acts on one of them. It changes the datagram size the managed arm reaches on macOS and nothing else; it does not touch a handshake message, an acknowledgement threshold or a fingerprint profile, and no benchmark cell, `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` changed.

**The defect, from code.** `UdpSocketTransport.PathProbeLimit` was `((Linux and offload on) or Windows send offload) and IPv4`, so on macOS it returned 0, the path-MTU search never started, and the managed arm stayed at 1200-byte datagrams. It is the bug class F3 fixed on Windows (`6298e5280`), and the counts below show the same signature: 96.5 datagrams per 64 KiB transfer against the platform's 57.8, with the managed data datagrams (64.2 per transfer) at 1200 bytes.

**The fix.** One more term in the condition, `_macSearch`, set in the constructor to: the don't-fragment flag took on this socket, the socket is IPv4, and `UdpOffloadBatch.MacOsPathSearchEnabled(ProbeCeiling)`. The ceiling is the same `ProbeCeiling` of 1476 as on Linux and Windows, and the search never goes toward the loopback MTU (16384 on this machine). Nothing else is turned on: no batch read, no send offload, no GRO or GSO, `ReceiveQueued` still returns 0 and `UdpOffloadBatch.IsEnabled` is still false on macOS.

**What the search does on a plain BSD socket, checked rather than assumed.** A probe is an ordinary `sendto` of a larger datagram, acknowledged or lost like any other packet. Two properties of the macOS socket decide whether that is safe, and both were measured on macmini with .NET sockets (a throwaway probe in `/tmp`, deleted):

| Destination | Don't-fragment | 1472 | 1473 | 1476 | 1500 | 2000 | 8000 | 17000 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Loopback (MTU 16384) | on, `DontFragment` reads back true | arrives | not tried | arrives | arrives | arrives | arrives | `EMSGSIZE` |
| A real 1500-MTU path (macmini en0 to linuxmini) | on | sent | **`EMSGSIZE` at the call** | **`EMSGSIZE`** | **`EMSGSIZE`** | **`EMSGSIZE`** | not tried | not tried |
| The same path | off | sent | sent | sent | sent | sent | not tried | not tried |

So with the flag on, the kernel refuses a probe above the interface MTU instead of cutting it into fragments, and the search cannot be fooled by fragments that arrive and look like a usable size; with the flag off, the kernel accepts the same probe (`sendto` returns the full length and it goes out fragmented), which could make a size above the interface MTU look usable, and that is why the term requires the flag to have taken. On the real path the table records what `sendto` returned; a receiver was not run there. The refused probe is thrown as `SocketException(MessageSize)` from the send call, so `SendAsync` now turns that one error, for a datagram larger than the 1200 base and at most `ProbeCeiling`, into a lost probe (it returns 0): nothing went out, loss detection returns the size to the confirmed one after the usual three tries, and the datagrams queued behind it in the same flush are not dropped by an exception. A refusal of anything else, including the 65507-byte datagram that `QuicUdpTransportTests` sends to check the maximum, still reaches the caller; a first version swallowed that one too and failed `BatchSizeFamilyAndAnOversizedDatagramAreEdges` on macmini, so the filter is part of the fix. On a real 1500-MTU path the ceiling of 1476 is above the 1472 an Ethernet payload carries, so the search there settles at 1472 through those refusals; the measurements below are loopback only and do not exercise that case end to end.

`UdpOffloadBatch.MacOsPathSearchEnabled` also runs one probe per process: an ordinary loopback socket pair with the flag on carries a 1476-byte datagram intact. A failure turns the search off, which leaves the path at 1200.

**`TITANIUM_UDP_OFFLOAD`.** On macOS `UdpOffloadBatch.IsEnabled` is always false (its probe is Linux-only), so the switch means nothing to the macOS send path itself. It still gates this search through its own property, as on the other platforms: with `TITANIUM_UDP_OFFLOAD=0` the managed arm is back at 96.5 datagrams per transfer and 1051.9 µs per transfer, the same as before the change.

**Datagrams per 64 KiB transfer, managed arm, macmini, three sources.** Release, `~/.dotnet/dotnet` with `DYLD_LIBRARY_PATH=/opt/homebrew/lib` for each launch only, runtime 10.0.15, libmsquic 2.6.4, same machine and session, the build before and the build after. The first two rows are `probe quic-cell managed 8 20` and `probe quic-loop managed bulk 8`; the third is `netstat -s -p udp` taken around `probe quic-loop managed bulk 60 200 2000` (2,200 transfers including the warm-up).

| Source | Before | After | Platform arm |
| --- | ---: | ---: | ---: |
| System IPv4 UDP counters (`quic-cell`), sent / received | 96.5 / 96.6 | **72.4 / 72.4** | 57.8 / 57.8 |
| Managed path counters (`quic-cell`), sent datagrams / send syscalls | 96.6 / 96.6 | **72.4 / 72.4** | not counted |
| `quic-loop managed bulk` counters, sent datagrams | 96.6 | **72.5** | not counted |
| `netstat -s -p udp`, output / received | 96.4 / 96.5 | **72.4 / 72.5** | not run |
| Data datagrams the listener received (`listener-datagrams`) | 64.2 | 48.1 | not counted |
| ACK-only datagrams sent | 32.2 | 24.2 | not counted |
| Send syscalls per transfer | 96.6 | 72.4 | not counted |
| Thread-pool items per transfer | 103.2 | 77.8 | 15.0 |
| All-thread bytes allocated per transfer (probe) | 80,532 | 76,804 | 67,691 |

The three sources agree to a tenth of a datagram, and they agree with the Windows result of the same fix (96.4 to 72.4). The target moved from 96.5 toward the platform's 57.8 and stopped at 72.4: 24 fewer datagrams (-25%), 8 of them ACK-only, the same shape as Windows. The remaining 14.6 datagrams over the platform (72.4 against 57.8) are the acknowledgement-only datagrams (24.2 per transfer, one datagram per client wake, `client-datagrams-per-wake` 1.00), which the platform stack batches and this arm cannot, because macOS has no batch read. That is the F5b input and is not touched here. After the final code the same counts repeat (72.4 / 72.4, 72.5, netstat 72.5 / 72.5), so the measured build is the committed code. The platform arm's mean packet on the loopback interface is 1201 to 1202 bytes (IP header included) with 57.8 datagrams; this unit does not infer the platform's datagram size from that.

**Fixed bulk cell, managed against platform, before and after.** `dotnet Titanium.Managed.Benchmarks.dll --filter '*QuicHandshakeBenchmarks*' '*QuicSmallFlowBenchmarks*' '*QuicBulkBenchmarks*'` from two separate clones of `069d8774b` (one unchanged, one with this change), each built and run from its own tree, `TITANIUM_QUIC_PLATFORM_LISTENER=1`, the child BenchmarkDotNet process launched fresh each time, nine launches per arm in alternating before and after order (launches 1 to 3 first, then 4 to 6, then 7 to 9 on the final code). Every figure is the median of the per-launch medians; the ratio is platform median over managed median. All 18 launches exited 0, all 108 result rows were present, and no benchmark was reported as failed: **0 failures**.

Launches 7 to 9 (final code, the three launches that make the headline), per 64 KiB transfer:

| Arm | Build | Median | p95 | Allocated | Failures |
| --- | --- | ---: | ---: | ---: | ---: |
| Managed | before | 1215.8 µs | 1261.0 µs | 78.57 KB | 0 |
| Managed | after | **936.2 µs** | 962.7 µs | 74.96 KB | 0 |
| Platform | before | 452.9 µs | 519.7 µs | 66.23 KB | 0 |
| Platform | after | 434.7 µs | 517.3 µs | 66.21 KB | 0 |

Bulk ratio (platform over managed): **0.373 before, 0.464 after**, managed -23.0%. The managed launches do not overlap: before 1207.5 to 1236.3 µs, after 936.1 to 945.7 µs. Allocation is 3.6 KB lower per transfer because fewer datagrams are sent, and the stack's own share is still above the platform's (74.96 against 66.21 KB). Across all nine launches the managed median is 1227.6 µs before and 944.1 µs after (-23.1%), ratio 0.369 against 0.466, p95 1273.6 against 970.0 µs. Launches 1 to 3 ran in a noisier minute for this machine and are the widest: managed before 1546.8, 1581.8, 1304.6 µs, after 1149.4, 1148.1, 930.5 µs (ratio 0.278 against 0.383), and across all 18 launches the slowest managed after (1149.4 µs) is still below the fastest managed before (1199.9 µs). The platform median itself moves 400 to 510 µs from launch to launch, so the ratio's spread is the platform's as well as the managed arm's. The earlier record's 0.383 sits inside that range.

Short cells, same launches, final code (launches 7 to 9), and all nine:

| Cell | Arm | Before median | After median | After p95 | Allocated | Failures |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Handshake, final code | Managed | 10597.0 µs | 10074.0 µs | 13228.0 µs | 179 KB (before 214 KB) | 0 |
| Handshake, final code | Platform | 1647.0 µs | 1657.0 µs | 1688.0 µs | 117.07 KB | 0 |
| 100-byte, final code | Managed | 113.2 µs | 114.0 µs | 118.8 µs | 64.91 KB | 0 |
| 100-byte, final code | Platform | 115.3 µs | 113.3 µs | 130.1 µs | 65.07 KB | 0 |
| Handshake, all nine | Managed | 10597.0 µs | 10074.0 µs | 12646.0 µs | 145 KB (before 174 KB) | 0 |
| 100-byte, all nine | Managed | 113.2 µs | 114.0 µs | 121.2 µs | 64.91 KB | 0 |

Handshake ratio 0.155 before and 0.164 after in launches 7 to 9 (0.156 and 0.165 over all nine; the record above had 0.144). 100-byte ratio 1.019 before and 0.994 after in launches 7 to 9 (0.982 and 0.979 over all nine; the record above had 0.994). Managed handshake -4.9% and managed 100-byte +0.7% over all nine launches (+0.7% in launches 7 to 9 too), both inside the launch-to-launch spread of those cells (managed handshake launch medians 9.3 to 11.4 ms, 100-byte 102 to 127 µs), and neither is a regression above 1%. The managed handshake's allocated column varies from 126 to 224 KB from launch to launch in both builds, and its `Exceptions` column from 4 to 82 per invocation in both, so neither moves with this change. The search cannot start in these cells: it waits for the handshake and 32 KiB of data, and the 100-byte cell moves 5 KB per invocation. To confirm that outside BenchmarkDotNet, five alternating 5 s runs of the Tier-1 loops, before and after: `probe quic-loop managed small` 71.0, 70.6, 69.7, 69.9, 69.9 µs against 70.2, 68.8, 70.4, 69.1, 69.5 µs (mean 70.2 against 69.6, -0.9%); `probe quic-handshake managed` 9171.6, 9144.7, 8949.7, 8837.4, 9043.2 µs against 9196.1, 8940.0, 9010.5, 9167.9, 9050.4 µs (mean 9029.3 against 9073.0, +0.5%). Both are within 1%.

**Gates.** `Titanium.Quic.Tests` Release, `TestCategory!=Slow&TestCategory!=Perf`, one `dotnet test` at a time, `TITANIUM_SOAK_SECONDS` unset, loopback ephemeral ports only: this Windows PC 250 passed, 0 failed with `TITANIUM_UDP_OFFLOAD` unset and again with it at `0`; linuxmini, in a separate clean clone at `8e3c90794` (the shared checkout and the other worktree were not touched, nothing stashed, reset, checked out or cleaned), 250 passed, 0 failed in both modes; macmini 249 passed with 1 skipped (`APlatformClientReachesTheManagedListener`, which needs the platform listener switch) and 0 failed with `TITANIUM_UDP_OFFLOAD` unset, and the same 249 passed, 1 skipped, 0 failed with it at `0`. The set includes the path-MTU, black-hole, simulator and Linux wire tests. `QuicLinuxWireTests.ALiveConnectionRaisesItsDatagramSizeToTheCapWhereTheOffloadIsOn` now also runs on macOS (its `PathSearchOn` includes the macOS search) and passes on macmini: both ends reach a `PathMtu` of 1476, and with the switch at `0` the same test asserts both stay at 1200. `pwsh tools/ci/preflight.ps1 -Mode build` passed, and `actionlint` passed.

**Decision: KEEP.** Managed datagrams per transfer fell from 96.5 to 72.4 in all four sources; the fixed bulk cell improved 23% with non-overlapping launch ranges (the bar was "beyond the run-to-run spread"); handshake (-4.9%) and 100-byte (+0.7%) did not regress by more than 1% and the search cannot start inside them; there are no new failures, and the search did not collapse on macOS (the ceiling reached 1476 on both ends, and the loopback does not refuse a 1476-byte datagram). The bulk cell is still far from the 0.98 bar (0.464), and the remaining gap is the 24.2 ACK-only datagrams per transfer that a batch read would remove, which is F5b and is not part of this unit. Not claimed: that the search is exercised against a real 1500-MTU path by the QUIC stack (only the socket-level refusal is measured there), and no claim about the platform stack's datagram size.

#### macOS QUIC handshake: the signature key (crypto path, fingerprint-neutral)

**Label: crypto path, fingerprint-neutral. FIXED.** Product commit is the one that adds this section. The change is which object holds the server's (and a client certificate's) private key; the signature it produces, the signature scheme, the cipher, the groups, the extensions and every handshake message are byte for byte what they were, and no fingerprint profile is read. No benchmark cell, `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` changed, and the Inspector default was not touched.

**The defect.** The managed macOS handshake was 10,074 µs against the platform's 1,657 µs (ratio 0.164), where Windows reads 1.91 and linuxmini 1.47. The path-MTU fix had moved it 4.9%. The cause is the private key the server signs `CertificateVerify` with. `TlsBenchHarness.CreateEcdsa` returns a certificate that came out of `X509CertificateLoader.LoadPkcs12`; on macOS `certificate.GetECDsaPrivateKey()` is then an `ECDsaSecurityTransforms` key backed by a keychain item, and every `SignData` with it takes about 5.75 ms (ECDSA P-256) and 18.3 ms (RSA 2048). The same key as plain key material (`ECDsa.Create(ExportParameters(true))`, also `ECDsaSecurityTransforms`) signs in 0.14 ms and 1.05 ms for RSA. The platform arm does not pay it: its whole handshake, signature included, is 1.65 ms, so it signs somewhere other than the keychain (libmsquic is built on OpenSSL 4; the route System.Net.Quic takes to hand it the key was inferred from that timing and not traced).

**Hypotheses ruled out, with the number.** Managed ECDSA is not the cause: `Titanium.Tls` signs and verifies through the platform `ECDsa`/`RSA` (`CertificateKeys`, `TlsCertificateVerifier`); the only managed asymmetric code in a handshake is X25519. No ML-KEM runs either: without a fingerprint profile the client offers X25519 and secp256r1 and one X25519 share, so the hybrid group (managed on macOS because `MLKem.IsSupported` is `False` there) is not in play. Not the network: counts below. Not the listener: one `ManagedQuicListener` create and dispose is 28.9 µs on macmini. Not the managed AES-GCM: it is not in the macOS default (`policy-enabled=False`), and `probe gcm-micro` on macmini shows the managed cipher 7x faster than the platform `AesGcm` there (decrypt 0.430 against 3.117 µs, encrypt 0.362 against 2.831 µs per 1440-byte record, median of three passes), the opposite of Windows.

**Counts per handshake, before the fix, same session.** `probe quic-handshake` (the benchmark's connect and close, 50 warm-up handshakes, then a timed loop), with `netstat -s -p udp` and `netstat -ib -I lo0` taken around the whole process as a second source. Both sources agree to a hundredth.

| Per handshake | Managed before | Managed after | Platform |
| --- | ---: | ---: | ---: |
| System IPv4 UDP datagrams sent / received | 12.62 / 12.63 | 11.02 / 11.02 | 7.95 / 7.95 |
| `netstat` output / received datagrams | 12.63 / 12.63 | 11.02 / 11.02 | 7.94 / 7.94 |
| Loopback bytes (`lo0` Obytes, IP headers included) | 4,343 | 3,817 to 3,820 | 6,525 to 6,544 |
| Managed counters: listener datagrams / listener wakes / client datagrams / client wakes | 5.80 / 3.43 / 5.41 / 5.41 | 5.01 / 3.98 / 4.07 / 4.07 | not counted |
| ACK-only datagrams / send syscalls | 5.82 / 12.62 | 5.01 / 11.02 | not counted |
| Thread-pool items | 77 to 101 | 118 to 124 | 9 |
| Process CPU, user + kernel | 8.8 to 9.2 ms | 3.65 to 3.85 ms | 1.90 ms |
| Wall, `probe quic-handshake` | 10.3 to 10.9 ms | 1.52 to 1.56 ms | 1.65 to 1.66 ms |

The managed arm sends 1.59 times the datagrams (12.62 against 7.95) and 0.67 times the bytes, so the 6x is not more round trips and not more bytes. It is also not the same datagrams at 6x the cost per packet: after the fix the managed arm sends 11.02 datagrams, still 1.39 times the platform's, in 1.52 ms, which is 138 µs per datagram. A listener is created per handshake in this cell on both arms (the managed one costs 28.9 µs), and nothing about it is macOS-specific.

**Cipher, key type and signature, per arm.** Platform arm (libmsquic 2.6.4 over OpenSSL 4): `TLS_AES_256_GCM_SHA384`, ALPN `test`, certificate EC P-256 with `sha256ECDSA`. Managed arm: `TLS_AES_128_GCM_SHA256` (the QUIC client offers only `0x1301`, and the default server list starts with it), X25519 key exchange, the same P-256 certificate, signature scheme `0x0403` (ecdsa_secp256r1_sha256), certificate signature `sha256ECDSA`. The two arms negotiate different cipher suites on the same certificate; that is not a cost, because the managed suite is the cheaper one on this machine, as the `gcm-micro` figures above show.

**Crypto timing alone, `probe handshake-crypto`** (new; Release, `~/.dotnet/dotnet`, runtime 10.0.15, 800 to 2000 iterations per row). The harness certificate is not changed; the RSA and ECDSA rows are diagnostics.

| Operation | macmini (M1, `ECDsaSecurityTransforms`) | Windows (`ECDsaCng`) |
| --- | ---: | ---: |
| X25519 public key, fixed base (managed) | 25.9 to 27.6 µs | 24.6 µs |
| X25519 agreement (managed) | 73.0 µs | 73.5 µs |
| ECDSA P-256 sign, certificate key | **5,750 µs** | 141 µs |
| ECDSA P-256 sign, in-memory copy of the same key | **141 µs** | not applicable |
| ECDSA P-256 sign, `ECDsa.Create(curve)` | 141 µs | not measured |
| ECDSA P-256 verify | 116 to 122 µs | 119 µs |
| RSA 2048 PSS sign, certificate key | **18,300 µs** | 485 µs |
| RSA 2048 PSS sign, in-memory copy of the same key | **1,049 µs** | not applicable |
| RSA 2048 PSS verify | 45 to 53 µs | 15 µs |
| `GetECDsaPrivateKey` per call | 4.2 µs | 679 µs |
| Same sign on a thread-pool thread / a new thread each time | 5,808 / 6,124 µs | not measured |

One handshake does two X25519 public keys and two agreements (about 200 µs together, 2% of the 8.4 ms gap), one signature and one verification. Only the signature differs by more than a hair between the keychain key and the in-memory key. Timed inside the real handshake with a throwaway stopwatch around the server's `SignData` (not committed): **6,121 µs per signature** with the keychain key in a 9,526 µs handshake, and 146 µs with the in-process copy in a 1,544 µs handshake.

**Share of the gap.** Handshake before 9,526 µs, after 1,544 µs in that pair of runs: 7,982 µs moved. The signature alone is 5,975 µs of it, **75%**, measured in place. The other 2.0 ms disappears with it and is not a separate cost: process CPU fell by 4.65 ms and the datagram count fell from 12.62 to 11.02, so it is the handshake waiting behind a 6 ms stall (delayed acknowledgements and thread wake-ups on the other threads), and it was not isolated further. The datagram count and the bytes account for none of the gap: after the fix the managed arm is level with the platform arm at 39% more datagrams. The X25519 work is about 2% of the gap and is unchanged.

**The fix.** `CertificateKeys.Ecdsa` and `CertificateKeys.Rsa` in `TlsEngine.Server.cs` now copy a key into process-held key material once, on first use, on macOS only: `ExportParameters(true)` then `ECDsa.Create` or `RSA.Create`, the original disposed, the exported private parameters zeroed. A key that cannot be exported (`CryptographicException`) is kept as it was, so a non-exportable or hardware-backed keychain key still signs, just at the keychain's speed. Other platforms are untouched. It only happens for keys the owner allowed to be exported.

**Tests.** `CertificateKeysTests` (8 tests in `Titanium.Tls.Tests`): an exportable and a default-flag P-256 key and RSA 2048 key each sign and the certificate's public key verifies, a P-384 key keeps its curve, the cache returns the same instance, a certificate without that key type gives null, and two macOS-only tests bound the cached signature at 2.5 ms for P-256 and 9 ms for RSA 2048 against measured 5.8 ms and 18 ms before (and 0.14 ms and 1.0 ms after); they report inconclusive elsewhere.

**Official cell after the fix**, macmini, three BenchmarkDotNet launches of the three QUIC cells in one command (`TITANIUM_QUIC_PLATFORM_LISTENER=1`, `DYLD_LIBRARY_PATH=/opt/homebrew/lib` for the launch only, `~/.dotnet/dotnet`), all exit 0, median of the three launch medians:

| Cell | Platform | Managed | Ratio | Managed before |
| --- | ---: | ---: | ---: | ---: |
| Full handshake | 1,659 µs (1,659, 1,645, 1,662) | **1,641 µs** (1,655, 1,641, 1,635) | **1.011** (was 0.164) | 10,074 µs |
| 100-byte exchange | 113.2 µs | 109.6 µs | 1.033 | 114.0 µs |
| 64 KiB bulk, per transfer | 440.5 µs | 931.9 µs | 0.473 | 936.2 µs |

The handshake is 6.1 times faster and now passes its bar (at least 1.00); the 100-byte and bulk cells did not move, as expected, because the signature is a handshake cost only. The managed handshake now allocates 194 to 203 KB against the platform's 117 KB. Bulk is unchanged at 0.47 and is the F5b receive-path work.

**Follow-up for the user, not done here.** The managed AES-GCM is 7x faster than the platform `AesGcm` on this machine and is not in the macOS default (`QuicManagedAesGcm` states macOS is unmeasured). That is now measured for the micro case; whether it moves the bulk cell was not tried, and the default was not changed.

**Gates.** `Titanium.Tls.Tests` and `Titanium.Quic.Tests` Release, `TestCategory!=Slow&TestCategory!=Perf`, one `dotnet test` at a time, `TITANIUM_SOAK_SECONDS` unset: Windows Tls 247 passed and 2 skipped (the two macOS-only tests), Quic 250 passed; macmini Tls 237 passed, 12 skipped (the OpenSSL and platform-TLS-1.3 tests that cannot run there), 0 failed, Quic 250 passed, 0 skipped with the dyld path set; linuxmini, in a separate clean clone at the product commit (the shared checkout and the two other worktrees were not touched, nothing stashed, reset, checked out or cleaned), Tls 247 passed and 2 skipped, Quic 250 passed, 0 failed. `pwsh tools/ci/preflight.ps1 -Mode build` passed and `actionlint` passed.

## macOS .NET 11 verification

Measurement only. No benchmark cell ran, no product code changed, and no test changed. This section records whether a server `SslStream` on macmini can complete TLS 1.3 at all on a second runtime, and it decides nothing about the sweep: the sweep is a later unit and only runs if this server works.

**Machine and the second runtime.** Apple M1 (8 cores), 16 GB, macOS 26.6.2 (25G83), Arm64. .NET 11 was installed side by side with `dotnet-install.sh --channel 11.0 --quality GA --install-dir "$HOME/.dotnet11"`; nothing was replaced and nothing else was installed. `~/.dotnet` still holds SDKs 10.0.202 and 10.0.404 with runtimes 10.0.6 and 10.0.15, `~/.zshrc` and `~/.zprofile` were not changed, and `DOTNET_ROOT` is still `/Users/jehonathant/.dotnet` in a non-interactive shell. The 11 host is addressed only by absolute path, `$HOME/.dotnet11/dotnet`.

| Reading | Value |
| --- | --- |
| `$HOME/.dotnet11/dotnet --version` | **11.0.100** |
| `$HOME/.dotnet11/dotnet --list-runtimes` | Microsoft.AspNetCore.App 11.0.0, Microsoft.NETCore.App **11.0.0** |
| `$HOME/.dotnet11/dotnet --list-sdks` | 11.0.100 |
| `RuntimeInformation.FrameworkDescription` inside the probe | **.NET 11.0.0** |
| `~/.dotnet` (untouched) | SDKs 10.0.202 and 10.0.404; runtimes 10.0.6 and 10.0.15 |

**The probe.** A Release console probe in `/tmp/macprobe*` (never in the repo, deleted after the run), targeting `net11.0`, built with `$HOME/.dotnet11/dotnet build -c Release` and run on runtime 11.0.0. It listens on a loopback ephemeral port, serves with `AuthenticateAsServerAsync` and `SslServerAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls13 }` over a self-signed P-256 certificate, and pairs it with a client `SslStream` asking for the same. It prints the negotiated protocol and cipher suite on success, or the exception type and full message on failure, and every trial is bounded by a watchdog so a handshake that never returns is recorded rather than stalling the run. `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` was set to `1` for the probe process only. It is never a parity setting and was unset for every other use.

**The three results.**

| Case | Result |
| --- | --- |
| Client `SslStream`, `Tls13`, switch `1` | **works** — `Tls13 / TLS_AES_256_GCM_SHA384` |
| Server `AuthenticateAsServerAsync`, `EnabledSslProtocols = Tls13`, self-signed certificate, switch `1` | **works** — `Tls13 / TLS_AES_256_GCM_SHA384` |
| Server `AuthenticateAsServerAsync`, `EnabledSslProtocols = Tls13`, same certificate, switch unset | **throws** — `System.Security.Authentication.AuthenticationException: Authentication failed, see inner exception.` wrapping `System.PlatformNotSupportedException: The requested security protocol is not supported.` |

The client case is what .NET 10 could already do with the switch. The server case is the new result and it contradicts the earlier entry on this page: a server `SslStream` on macmini does complete TLS 1.3 on runtime 11.0.0 with the switch set, where it threw on both 10.0.6 and 10.0.15. On runtime 10.0.15 the same probe still throws the same `PlatformNotSupportedException` at the server and fails 0 of 3 cross-process pairs, so the change is the runtime and not the harness.

**Verified against independent peers, so the server result is not an artifact of pairing two `SslStream` objects.** Against OpenSSL 4.1.0 on the same machine, `s_client -tls1_3` completes with `Protocol: TLSv1.3` and `Cipher is TLS_AES_256_GCM_SHA384` while the .NET 11 server prints `server: WORKS Tls13/TLS_AES_256_GCM_SHA384`; with the switch unset the same client gets `tlsv1 alert protocol version` (SSL alert 70) and the server throws the `PlatformNotSupportedException` above. In the other direction a .NET 11 client against `s_server -tls1_3` completes at `Tls13 / TLS_AES_256_GCM_SHA384`. Server and client in two separate .NET 11 processes complete 22 of 22 pairs, all `Tls13 / TLS_AES_256_GCM_SHA384`, 67 to 93 ms per handshake. Controls keep their meaning: `Tls12` on both sides completes on both transports with the switch set and unset, negotiating `Tls12 / TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384`.

**The shape the benchmark harness uses does not complete TLS 1.3, and that is what would block a cell, not the platform stack.** `TlsBenchHarness` runs both peers in one process, the server on a dedicated thread and the client on the calling thread, over either a loopback socket (`TransportKind.Loopback`) or its own 32 KiB `BlockingPipe` pair (`TransportKind.Memory`). In that single-process shape on runtime 11.0.0 with the switch set:

| Transport | Auth calls | One handshake per process | Repeated handshakes in one process |
| --- | --- | ---: | --- |
| In-memory `BlockingPipe` | sync | 12 of 12 complete | handshake 1 completes, handshake 2 never returns (3 of 3 processes stopped at 1 of 10, 60 s watchdog) |
| In-memory `BlockingPipe` | async | 6 of 6 complete | handshake 1 completes, handshake 2 never returns (3 of 3 processes stopped at 2 of 10) |
| Loopback socket | sync | 1 of 12 complete | 0 of 10, stalls on the first handshake (3 of 3 processes) |
| Loopback socket | async | 0 of 6 complete | 0 of 10, stalls on the first handshake (3 of 3 processes) |

A `sample` of a stalled process shows the main thread parked in `_pthread_cond_wait` with the managed frames unnamed, and no CPU burn, so it is a wait that is never signalled rather than a slow handshake. The stall is specific to the 1.3 handshake on runtime 11 in this shape: the same probe with `Tls12` on both sides completes 5 of 5 on both transports, with the switch set and unset. On runtime 10.0.15 the same in-process shape never stalls, because it throws instead.

**`probe gcm-micro` note.** The existing Release image (`benchmarks/Titanium.Managed.Benchmarks/bin/Release/net10.0/Titanium.Managed.Benchmarks.dll`), 1440-byte payload, 21 bytes of associated data, 200,000 iterations, three passes, medians, managed divided by platform:

| Runtime | Decrypt managed / platform (µs) | Ratio | Encrypt managed / platform (µs) | Ratio |
| --- | --- | ---: | ---: | ---: |
| 10.0.15 | 0.429 / 3.122 | 0.14 | 0.362 / 2.828 | 0.13 |
| 11.0.0 | 0.430 / 3.133 | 0.14 | 0.361 / 2.414 | 0.15 |

The managed cipher costs the same on both runtimes and the platform `AesGcm` does not improve on 11, so the roughly 7x advantage already recorded on this machine holds on the new runtime: about 7.3 times faster to decrypt and 6.7 to 7.8 times faster to encrypt. This is a note and not a verdict. No cell moved, and the macOS default stays on the platform cipher.

**Branch: the 1.2 fallback stays, and the reason for it changed.** A server `SslStream` on macmini does now complete TLS 1.3, so the ceiling recorded under "macmini platform TLS" was a runtime behaviour and not a permanent property of the platform stack. It still does not make the macOS TLS arm a same-protocol 1.3-vs-1.3 comparison, for two reasons that each hold on their own. The switch that makes it work is a client-redirecting experimental setting that must never be set for a benchmark run, and without it the server throws exactly as before. And even with it set, the single-process shape the cells use stalls after the first handshake, so no cell could be measured on 1.3 as things stand. Every macOS TLS row therefore keeps the label "managed TLS 1.3 vs platform TLS 1.2", handshake wins stay round-trip arithmetic rather than implementation wins, and bulk and small-exchange losses stay `FAIL`. What the next unit inherits is two concrete questions instead of a ceiling: whether the single-process 1.3 stall is a runtime-11 probe artifact or a real constraint on both peers in one process, and whether a later runtime makes the server work without the switch.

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
### PQ0. Sent-number set kept as ranges, not one hash entry per packet

- Cells: linuxmini QUIC 64 KiB bulk (0.08) and QUIC 100-byte exchange (0.40). Found by profiling before PQ1, so it is entered first.
- Evidence: a new `probe quic-loop managed <small|bulk> <seconds>` repeats the benchmark operation on one connection and prints the time per operation in blocks of 200. Managed small 100-byte exchange (µs per exchange, blocks of 200): 91, 118, 118, 114, 127, 128, 130, 132, 131, 170, 148, 140, 150, 166, 154, 158, 156, 165, 160, 180; managed bulk 64 KiB (µs per transfer, blocks of 200): 4836, 5512, 7661, 9501. The platform stack in the same loop reads 42.4 µs and 135.5 µs, flat. A cell that gets slower with the age of the connection is working on something that grows with the connection. `perf record -F 2000 -g` of the managed bulk loop (3 s, 552 transfers, `DOTNET_PerfMapEnabled=1`, `DOTNET_EnableWriteXorExecute=0`): `QuicLossRecovery.OnAck` 13.6% and `QuicLossRecovery.AcksUnsent` 8.9% of all samples as self time, the two largest managed frames, ahead of the whole socket and AEAD cost.
- Cause: `QuicAckTracker` never trims the first range, so the ACK frame's first range covers every contiguous packet the peer ever received (`Length = Largest - Smallest`, growing with the connection). `QuicLossRecovery.AcksUnsent` then walks every number in that range and probes a `HashSet<ulong>` that holds every packet number ever sent, so every ACK costs O(age of the connection), a connection costs O(packets squared), and the set itself grows by 8 bytes or more per packet for the life of the connection.
- Hypothesis: the check only asks whether every acknowledged number was sent, so a descending list of `(smallest, largest)` ranges answers it in O(ranges). Sent numbers are almost contiguous (a staged packet that is polled out of order leaves a hole until it is sent), so the list stays at one to three ranges and the ACK cost stops depending on the age of the connection. Expected: per-operation time flat across blocks, and a bulk cell that is no longer growing from about 4.8 ms. No behaviour change: the same numbers are accepted and refused.
- Change: new `QuicNumberRanges` (descending ranges of consecutive numbers, `Add` and `ContainsAll`) replaces the `HashSet<ulong>` per packet number space in `QuicLossRecovery`; `AcksUnsent` asks `ContainsAll` once per acknowledged range instead of once per acknowledged number. A first-range length that exceeds the largest number keeps the old behaviour (no check), and an ACK range of 2^62 numbers no longer loops for that long. Six new unit tests (in-order sends stay one range, a hole splits and heals, duplicates, the top and bottom of the number space, and a randomized comparison against a `HashSet` over 200 rounds).
- Tests on this PC in Release: `Titanium.Quic.Tests` 199 of 199 (the `Slow` and `Perf` categories excluded) and the `Perf` category 1 of 1.
- Probe after the change (same loop): managed small 100-byte exchange 77, 83, 86, 79, 78, 83, 86, 82, 79, 83 µs per exchange across the first ten blocks and 50.1 µs averaged over 120,000 exchanges (was 91 rising to 180); managed bulk 64 KiB 1548, 1565, 1364, 973, 972, 963, 925, 863, 801, 862 µs and 876 µs averaged over 6849 transfers (was 4836 rising to 9501 after 800 transfers). Flat from the 10th block on.
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs, median of the run medians, platform over managed): QUIC small 100-byte 107.9 µs to 78.2 µs (-27.5%), ratio 0.404 to 0.469; QUIC bulk 64 KiB 1.871 ms to 1.299 ms (-30.6%), ratio 0.079 to 0.092; QUIC handshake 1.441 ms to 1.349 ms (-6.4%, 1.190 to 1.161 against a platform median that moved from 1.715 to 1.567 ms). No TLS cell shares this code.
- **Keep.** Both QUIC cells improved by more than 27% and no other cell regressed. Both still fail, so PQ1 is next on each.
### PQ1. Acknowledge every second packet, and piggyback the rest

- Cells: linuxmini QUIC 100-byte exchange (0.47 after PQ0) and QUIC 64 KiB bulk (0.092 after PQ0).
- Evidence: `strace -f -c` on `probe quic-loop managed small` (2000 exchanges): 8029 `sendmsg` calls, which is 4.0 datagrams per exchange (the request, an ACK-only datagram for it, the echo, and an ACK-only datagram for the echo; two would carry the same data). On `probe quic-loop managed bulk` (300 transfers of 64 KiB): 30,417 `sendmsg` plus 1834 batched `sendmmsg` calls and 38,741 `recvmsg` calls, about 108 datagrams per transfer for about 56 packets of data, so about half the datagrams are ACK-only. `QuicConnectionCore` (`QuicHandshake.cs`, the receive path) calls `StageAck` for every ack-eliciting packet, which seals one ACK-only packet and sends it as its own datagram. Each datagram costs a `sendmsg`, a `recvmsg`, an epoll wake, a thread-pool hop, a seal, and an open on the other side.
- Hypothesis: RFC 9000 section 13.2.1 and 13.2.2 allow an endpoint to acknowledge at least every second ack-eliciting packet and to wait up to `max_ack_delay` (25 ms, already advertised in the transport parameters) otherwise, and an ACK may ride in any packet. Acknowledge at once in the Initial and Handshake spaces, before the handshake is complete, and when a packet arrives out of order; in 1-RTT, acknowledge on the second unacknowledged ack-eliciting packet, or after 25 ms, or inside the next STREAM packet this endpoint sends. Report the real `ack_delay` so the peer's RTT sample is not inflated. Expected: the exchange drops from 4 datagrams to 2 and the bulk transfer from about 108 to about 84, so the small cell should fall by about a third and the bulk cell by a fifth.
- Change: `QuicConnectionCore` counts unacknowledged ack-eliciting 1-RTT packets. The first one arms an acknowledgement deadline of `MaxAckDelay` (25 ms) that joins `NextTimeout()`; the second, a packet that arrives out of order, anything in the Initial or Handshake space, and anything before the handshake completes is acknowledged at once. `StageReady` writes a pending ACK frame in front of the STREAM frame of the first packet it stages and clears the pending state only once that packet is staged, so a packet the congestion window refuses does not lose it. The ACK frame reports `ack_delay` (units of 8 µs, the default exponent, capped at 25 ms) from the arrival of the largest packet to the moment the acknowledgement is built; `QuicConnectionSession.SendStream` and `Finish` call a new `ObserveTime` first so the clock covers the time an application write waited. Tests: five new in `QuicAckDelayTests` (a first packet is held and a second is acknowledged at once, a lone packet is acknowledged when the delay runs out, the echo carries the acknowledgement, a gap is acknowledged at once, the reported delay keeps the peer's smoothed RTT under 1 ms after a 20 ms hold). Two existing tests assumed one ACK-only datagram per packet and were corrected: the rebound-address test now advances the clock by `MaxAckDelay` before it polls the reply, and the unvalidated-path test acknowledges the keepalive's own packet number instead of the constant 1.
- Tests on this PC in Release: `Titanium.Quic.Tests` 204 of 204 with the `Slow` category excluded (that category is the soak, which this branch does not run locally). It includes the loss, retransmission, and simulator suites.
- Probe after the change (`probe quic-loop managed`): small 100-byte exchange 48.2 µs averaged over 124,386 exchanges (50.1 before); bulk 64 KiB 845 µs averaged over 7098 transfers (876 before), 1229 to 723 µs from the first to the twentieth block of 200.
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs, median of the run medians, platform over managed): QUIC small 100-byte 78.2 µs to 51.7 µs (-33.9%), ratio 0.469 to 0.770 (platform 36.7 to 39.8 µs); QUIC bulk 64 KiB 1.299 ms to 1.118 ms (-13.9%), ratio 0.092 to 0.134 (platform 119 to 149 µs); QUIC handshake 1.349 ms to 1.384 ms (1.161 to 1.233, platform 1.567 to 1.706 ms), so the handshake path, which never reaches the delayed branch, did not move beyond noise.
- **Keep.** Small improved 33.9% and bulk 13.9%, and no other cell regressed. Both still fail.
### PQ4. Wake the reader without allocating per datagram

- Cells: linuxmini QUIC 100-byte exchange (0.77 after PQ1) and QUIC 64 KiB bulk (0.134).
- Evidence: after PQ0 and PQ1 the profile of the managed bulk loop (`perf record -F 5000 -g`, 4 s, `probe quic-loop managed bulk`) has no frame above 5% that the application can change: `UdpSocketTransport.ReceiveAsync` 19.9% inclusive (it includes every continuation it runs inline), `FlushAsync` 10.7%, `QuicHeaderProtection.Mask` 4.9%, `QuicPacketProtector.Open` 4.1%, and the rest is `sendmsg`, `epoll_wait`, and thread-pool spin. `probe quic-loop` now also prints all-thread allocation: managed bulk allocates 366,661 bytes per 64 KiB transfer against 67,001 for the platform, and managed small 69,445 against 66,288. Each datagram runs `NotifyStreams`, which copies the stream list with `ToArray()` and, for each stream, allocates a new `TaskCompletionSource` and completes the old one; the client loop also calls it at the top of every pass. `ManagedQuicStream.Notify` does this whether or not a reader is waiting.
- Hypothesis: allocate the signal only while a reader is parked, remember a notification that finds nobody waiting as one pending flag, and reuse the stream array until a stream is added. That removes two allocations per datagram per stream and the extra completion, without changing when a parked reader wakes (it still resumes on the thread pool). Expected gain is small, a few percent of the bulk transfer, so it needs to clear the 3% bar to stay.
- Change (not landed): `ManagedQuicStream` held a `TaskCompletionSource` only while a reader was parked and kept one `pending` flag otherwise; `QuicConnectionSession.NotifyStreams` reused one stream array until `AddStream`. The 204 `Titanium.Quic.Tests` passed.
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs per set, three sets in the same session, medians of the run medians): the PQ1 tree measured immediately before reads bulk 1.136 ms and small 56.8 µs; the change reads bulk 1.035 ms and small 53.8 µs in the first set and bulk 1.138 ms and small 58.3 µs in the second, with the platform side moving between 139 and 212 µs (bulk) and 40 and 49 µs (small) across the same sets. The two sets of the same code disagree with each other by more than the claimed gain, so the effect is inside the noise of this machine, and the bar of 3% is not met on a stable reading.
- **Revert** (never committed). Allocation per datagram is not what the transfer is waiting on; the cost is a thread-pool hop and a system call per datagram.
### PQ8. Header-protection mask with AES-NI instead of one OpenSSL call per packet

- Cells: linuxmini QUIC 100-byte exchange (0.80 after PQ1) and QUIC 64 KiB bulk (0.12 to 0.15). Second entry on these two cells after the PQ4 miss; a miss here stops the QUIC playbook.
- Evidence: in the post-PQ1 bulk profile (`perf record -F 5000 -g`, `probe quic-loop managed bulk`) `QuicHeaderProtection.Mask` is 4.85% inclusive of all samples and `QuicPacketProtector.Open`, which authenticates and decrypts the whole 1200-byte packet, is 4.05%, so the 16-byte header mask costs more than the AEAD. `ERR_clear_error` is 1.5% self time in the same profile, the cost of a fresh OpenSSL cipher context per call. `Mask` calls `Aes.EncryptEcb` once per packet sent and once per packet received (a datagram costs two), and that call builds and frees an `EVP_CIPHER_CTX` for a single block.
- Hypothesis: one AES-128 block encryption with the AES-NI instructions (`System.Runtime.Intrinsics.X86.Aes`, round keys expanded once per key) takes tens of nanoseconds and is constant time. Use it for the default 128-bit header cipher when the instruction set is present and keep `Aes.EncryptEcb` for AES-256, ChaCha20, and every other CPU. Expected: removes about 8% of the per-datagram CPU in the profile, which should read as a few percent of the bulk cell and a smaller share of the small cell, so it must clear 3% to stay.
- Change: new `QuicAesBlock` (one AES-128 block with `System.Runtime.Intrinsics.X86.Aes`, ten round keys expanded once with `KeygenAssist`) and `QuicHeaderProtection` uses it for `QuicHeaderCipher.Aes128` when the instruction set is present; AES-256, ChaCha20, and CPUs without AES-NI keep the old `Aes.EncryptEcb` path (the `Aes` object is no longer created when the fast path is used). Constant time: the instructions have no data-dependent branches or table lookups, and the key schedule runs once per key. Tests: four new in `QuicAesBlockTests` (FIPS-197 vector, 2000 random keys and blocks against `Aes.EncryptEcb`, wrong key lengths refused, and `QuicHeaderProtection.Protect` against a hand-computed mask over 200 random packets). The existing RFC 9001 header-protection vectors in the suite now run through the new path on this PC.
- Tests on this PC in Release: `Titanium.Quic.Tests` 208 of 208 (`Slow` excluded).
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs, median of the run medians, baseline taken immediately before on the committed tree in the same session, platform over managed): QUIC bulk 64 KiB 1.233 ms to 0.933 ms (-24.3%), ratio 0.126 to 0.172; QUIC small 100-byte 61.3 µs to 46.5 µs (-24.1%), ratio 0.772 to 0.965; QUIC handshake 1.441 ms to 1.394 ms (-3.3%), ratio 1.235 to 1.279. The platform medians in the two sets are within noise of each other (bulk 155 and 161 µs, small 47.3 and 44.9 µs).
- **Keep.** Both QUIC cells improved by 24% and nothing regressed. The small cell is at 0.965, below the 0.98 floor of the noise band, so it still counts as `FAIL` until a later entry or a re-measurement lifts it.
### PT7. Field multiply and square with the carry fused into each column

- Cells: linuxmini TLS full handshake, loopback (0.89) and in-memory (0.85). First entry on these cells since PT1b.
- Evidence: `perf record -F 5000 -g` of `probe handshake-loop managed memory` (5590 handshakes, 1073.5 µs each; platform 934.9 µs) puts `Curve25519Field.Mul` at 13.8%, `Square` 7.8%, `Carry` 3.3% and `MulSmall` 0.6% of all samples (self time), 25.5% together, and `X25519.ScalarMult` is 24.8% inclusive. The two agreement ladders are the only ones left after PT1b, at 127 to 133 µs each. `Mul` and `Square` hold ten 64-bit accumulators, ten inputs and four `19 *` values live at once, which is more than the 16 general registers, and `Carry` then spends four compare-and-add steps (`AddCarry`) folding each column's carry into the next.
- Hypothesis: computing the columns one after another, with each column's carry used as the starting value of the next column's low accumulator, removes the `AddCarry` steps and keeps only two accumulators live at a time. The output limbs are bit-for-bit the ones the old schedule produced, so nothing else changes. Expected: 10% to 20% off the field time, which is 3% to 5% of a handshake, so this cell may need a second entry to pass.
- Change: `Curve25519Field.Mul` and `Square` compute the five columns in order, each starting from the previous column's carry, then call a shared `Fold` (the tail of the old `Carry`). `Carry` still serves `MulSmall` and now calls the same `Fold`. Output limbs are the ones the old schedule produced. Constant time: no branches or table lookups were added. Tests: new `RandomLimbsAtEveryBoundMatchBigInteger` (16,000 random pairs with limbs of 51, 52, 53, and 54 bits, product, square, and a chained product, all against `BigInteger`).
- Tests on this PC in Release: `Titanium.Tls.Tests` 241 of 241 (`Slow` and `TimingSideChannel` excluded), `Titanium.Quic.Tests` 209 of 209 (`Slow` excluded).
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs, median of the run medians, baseline taken immediately before on the committed tree in the same session): full handshake loopback managed 1.328 ms to 1.244 ms (-6.3%), platform 1.150 and 1.151 ms, ratio 0.866 to 0.926; full handshake in-memory 1.122 ms to 1.050 ms (-6.4%), platform 935.8 and 943.6 µs, ratio 0.834 to 0.899; resumed handshake loopback 960.9 to 878.9 µs (-8.5%); resumed in-memory 724.3 to 650.3 µs (-10.2%); QUIC handshake 1.380 to 1.357 ms (-1.7%). Allocation per handshake did not change.
- **Keep.** Both full-handshake cells improved by more than 3% and nothing regressed. They are still below the 0.98 floor, so they stay `FAIL`; the accumulator carry is the next thing in the profile.
### PT8. Field products without the stack round trip in `Math.BigMul`

- Cells: linuxmini TLS full handshake, loopback (0.926 after PT7) and in-memory (0.899 after PT7). Second entry on these cells; PT7 was a keep, so the miss counter is at zero.
- Evidence: the JIT listing of `Curve25519Field.Mul` (`DOTNET_JitDisasm`, Release, this PC) shows every `Accum` as `lea rbx, [rsp+0xD0]`, `mulx`, a store of the low half through that address, and a reload of the same stack slot (25 times in `Mul`), plus a further dozen spills of the `19 *` values and the inputs. `Math.BigMul(a, b, out low)` writes the low half through a pointer, which makes the local address-exposed even after inlining, so the low half of each product leaves and re-enters a register. `Mul` and `Square` are 21.6% of all samples in the PT7 profile.
- Hypothesis: on x64 with BMI2, `Bmi2.X64.MultiplyNoFlags(a, b)` returns the high half in a register and `a * b` gives the low half with one `imul`, which keeps both in registers and drops the store and reload. On ARM64, `ArmBase.Arm64.MultiplyHigh`. Other CPUs keep `Math.BigMul`. Expected: 15% to 25% off `Mul` and `Square`, which is 3% to 5% of a handshake.
- Change: `Accum` computes the low half as `left * right` and the high half with a new `High` helper: `Bmi2.X64.MultiplyNoFlags` when BMI2 is present, `ArmBase.Arm64.MultiplyHigh` on ARM64, `Math.BigMul` otherwise. Constant time: `mulx` and `imul` have no data-dependent timing. The fallback keeps every CPU correct. The new JIT listing of `Mul` is 407 lines against 416 and has 65 stack references against 83; the per-product store and reload through a pointer are gone.
- Tests on this PC in Release: `Titanium.Tls.Tests` 241 of 241 (`Slow` and `TimingSideChannel` excluded); the two X25519 `TimingSideChannel` tests pass.
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs, median of the run medians, baseline is the PT7 set measured about 15 minutes earlier on the same machine, platform over managed): full handshake loopback managed 1.244 ms to 1.138 ms (-8.5%), platform 1.151 and 1.174 ms, ratio 0.926 to 1.032; full handshake in-memory 1.050 ms to 923.2 µs (-12.1%), platform 943.6 and 970.6 µs, ratio 0.899 to 1.051; resumed loopback 878.9 to 719.4 µs (-18.1%); resumed in-memory 650.3 to 512.2 µs (-21.2%); QUIC handshake 1.357 ms to 1.357 ms (0%). The platform side drifted up by 2% to 3% between the sets, which works against the claimed gain.
- **Keep.** Both full-handshake cells pass at 1.03 and 1.05 and nothing regressed. The rest of the TLS and QUIC cells are re-measured in the final full run.
### PQ9. Compile the QUIC datagram path fully optimized on first call

- Cells: linuxmini QUIC 100-byte exchange (0.95 in the 2026-11-29 table; 0.91 in a same-session baseline of three runs at `e9399bc80`, platform 59.8, 48.7, 45.2 µs against managed 51.6, 53.5, 56.8 µs) and QUIC 64 KiB bulk (0.19 in the table; 0.24 in the same baseline, 1097, 964, 838 µs managed against 252, 232, 139 µs platform). First entry on either cell in this retry; the miss counter is at zero for both (PQ4 missed and PQ8 kept in the previous pass).
- Evidence, from a long-running probe against the benchmark cell. `probe quic-loop` now runs the small cell as 50 exchanges per call, which is the shape BenchmarkDotNet uses (the earlier probe blocked the main thread once per exchange and read 30 µs against 43 µs platform, so it never showed the 0.95). In a six-second process the managed small exchange is 29.9 and 30.4 µs against the platform's 43.1 and 40.3 µs, and managed bulk is 651 and 662 µs against 148 and 151 µs. The benchmark cell is one warm-up and ten invocations of 50 exchanges (about 30 ms after setup), so it measures code that is still tier-0. Three runs with `DOTNET_TieredCompilation=0` give managed small 34.6, 31.2, 33.6 µs (median 33.6) against platform 50.3, 42.7, 40.6 µs (median 42.7), a ratio of 1.27 (was 0.91), and managed bulk 746, 657, 694 µs (was 1097, 964, 838), a gain of 28% on the bulk cell as well. The same probe with tier-up disabled (`DOTNET_TC_CallCounting=0`) holds at 45.6 µs per exchange for five seconds, against 31.8 µs with default tiering and 31.0 µs with tiering off, so the cost is tier-0 code and not any growth in state. `perf record -F 10000 -g` of that run (`DOTNET_PerfMapEnabled=1`) puts 3.5% of all samples in tier-0 `Titanium.Quic` methods and 1.7% in tier-0 `System.Private.CoreLib` generic instantiations over Titanium types, spread flat over about 200 methods (the largest are `QuicLossRecovery.Remember` 0.16%, `QuicFlow.TakeReady` 0.14%, `FlushAsync` 0.13%, `ManagedQuicStream.ReadAsync` 0.10%, `AcceptDatagram` 0.09%, `TakePayload` 0.08%, `StageReady` 0.08%, `QuicLossRecovery.Arm` 0.07%). That is the PT1 finding again: the managed code is the first thing the benchmark runs only a few hundred times, so the tier-0 window is part of the cell.
- Hypothesis: `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` on the synchronous methods every datagram passes through (receive: `HandleDatagram`, `AcceptDatagram`, `TakePayload`, header and payload protection, frame reader, ack tracker, loss recovery; send: `StageReady`, `SealAndStage`, `PollTransmit`, flow `TakeReady`, send buffer, frame writer, varint codec) makes them compile fully optimized on the first call and lets the JIT inline the small helpers into them, which removes most of the tier-0 window the PT6 entry removed for the field arithmetic. The async state machines (`FlushAsync`, `ReadAsync`, `SendAsync`, `ReceiveAsync`) do not take the attribute from the method they come from, so they stay tier-0; `FlushAsync` also rents a 64 KiB buffer and a slice array before it knows whether anything is queued, so a flush that has nothing to send leaves the thread-pool thread through a state machine for nothing. The change is limited to the attribute and, for `FlushAsync`, a synchronous check before the state machine. Expected: the small cell moves toward the 34 µs of the tiering-off run, which is well over the 3% bar; the bulk cell moves toward 700 µs and still fails.
- Change (commit `17044f68c`): `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` on 125 synchronous methods of `Titanium.Quic` that a datagram passes through (`QuicConnectionCore` receive, stage, poll and timer methods, `QuicFlow` queue, take, flush and the send and receive buffers, `QuicLossRecovery`, `QuicAckTracker`, `QuicNumberRanges`, the packet protector and header protection, the packet, frame and varint codecs, `QuicIdentity`, the replay window, both congestion controllers, `UdpSocketTransport` address helpers, the session's sync methods, and the listener's sync helpers); no logic changed. `FlushAsync` is now a plain method that rents the buffers and runs the first drain, and only a flush that has a datagram to send enters the new `FlushQueuedAsync` state machine; a flush with nothing queued returns a default `ValueTask`.
- Tests on this PC in Release: `Titanium.Quic.Tests` 208 of 208 (`Slow` and `Perf` excluded).
- Re-measurement (linuxmini, full suite, 3 BenchmarkDotNet runs each, median of the run medians, baseline is the same suite on the `e9399bc80` tree run immediately before in the same session, platform over managed): QUIC small 100-byte exchange 50.83 µs to 35.62 µs (-29.9%), ratio 0.884 to 1.301 (platform 44.96 and 46.34 µs); QUIC bulk 64 KiB 926.4 µs to 738.6 µs (-20.3%), ratio 0.181 to 0.219 (platform 168.0 and 161.4 µs); QUIC handshake 1.234 ms to 1.142 ms (-7.5%), ratio 1.460 to 1.597. The TLS cells, whose code this entry does not touch, moved by noise only: handshakes full loopback 1.092 to 1.096 ms and in-memory 857.0 to 858.9 µs, resumed 723.2 to 717.5 µs and 518.1 to 514.5 µs, 256 MiB bulk 165.4 to 162.9 ms, 95.9 to 93.8 ms, 59.3 to 59.5 ms, and 59.6 to 60.7 ms (in-memory 64 KiB; the run medians overlap, 58.9 to 59.6 against 57.4 to 60.7), 100-byte and 1 KiB exchanges 18.59 to 18.50, 12.85 to 12.71, 19.42 to 19.68, and 13.56 to 13.52 µs. The TLS stack does not call any changed method.
- **Keep.** The small cell improves 29.9% and passes at 1.30; the bulk cell improves 20.3% and still fails at 0.22. No cell the change can reach regressed.
### PQ10. Drain the datagrams that are already queued before notifying readers and flushing

- Cell: linuxmini QUIC 64 KiB bulk, 0.22 after PQ9 (the QUIC small cell passes at 1.30 after PQ9 and is not the target). Second entry on the bulk cell in this retry; PQ9 was a keep, so the miss counter is at zero.
- Evidence: `probe quic-loop bulk 6` at `17044f68c`, three runs alternating managed and platform: managed 608, 739, 628 µs per 64 KiB (the managed cell is bimodal between about 610 and 740 µs), platform 141, 128, 138 µs; allocation 362 KB against 67 KB per transfer. A `perf record -F 10000 -g` of the managed loop (5 s, about 7700 transfers, 56 data datagrams each) has no self-time frame above 1.3% on the managed side; the listener's `RunAsync` frame with its children is about 10 µs of CPU per received datagram, which is the whole per-transfer time (56 x 11.6 µs = 650 µs), so the server's receive loop is the serial stage the transfer waits on. Each pass of that loop, for every datagram, arms a cancellation timer (`QuicReceiveWait.Arm`), locks the listener and every session to compute the next deadline (`NextDelay`), copies the datagram into a new array, and after `Handle` runs `FlushAsync` (two pool rents, a drain, two returns), `NotifyStreams` (a stream array and a new `TaskCompletionSource` that wakes the parked reader on the thread pool) and `Expire` and `Publish`. When the sender is faster than that loop, which it is here (seal plus one `sendmmsg` per 7 datagrams), the socket already holds the next datagram when the loop comes back to it, so all of that per-datagram work is repeated for a datagram that is already waiting.
- Hypothesis: after `Handle`, keep receiving while `Socket.Available` reports a datagram (at most 16 in a row, inside the same armed wait and with the same cancellation token), run only `Handle` for those, and do the flush, the reader notification, and the publish check once at the end of the burst. The client loop gets the same burst. Nothing changes when a single datagram is queued: the burst is empty and the pass is the old one plus one `ioctl`. Handshake datagrams (a connection that is not yet published) keep the old per-datagram path. Reader wake-ups and ACK flushes fall from one per datagram to one per burst, and the ACK packets staged inside a burst leave through one `sendmmsg` (the drain already batches). Expected: 10% to 25% off the receive loop's per-datagram cost, which is over the 3% bar if bursts are common; the cell still fails unless the loop cost falls by more than 4x.
- Change (commit `33da8909e`, reverted by `e8d0816de`): `QuicConnectionSession.MaxReceiveBurst` of 16; the listener's `RunAsync` and the client's `RunClientAsync` kept receiving while `DatagramPending` and ran `Handle` alone for those datagrams, and a new `FlushDirtyAsync` (listener) or the single `NotifyStreams` plus `FlushAsync` (client) ran once at the end of the burst. `Titanium.Quic.Tests` 209 of 209 in Release (`Slow` excluded).
- Re-measurement (linuxmini): `probe quic-loop bulk 6`, three runs, managed 1058, 1503, 1224 µs per 64 KiB against 608, 739, 628 µs before and platform 135, 139, 129 µs; BenchmarkDotNet, 3 runs, median of the run medians: bulk 738.6 to 988.2 µs (+33.8%, ratio 0.219 to 0.173), small 100-byte 35.62 to 36.74 µs (+3.1%, ratio 1.301 to 1.431 against a platform median that moved from 46.3 to 52.6 µs).
- **Revert** (`e8d0816de`). The burst made the cell 34% slower, not faster. Holding the ACKs for a burst of up to 16 datagrams delayed the acknowledgements that open the sender's window, so the transfer is waiting on ACK round trips rather than on the per-datagram CPU cost of the receive loop. That is a miss on the bulk cell (first miss since PQ9). It also names the next suspect: what limits the bytes in flight, which is the congestion window or a cap, and not the receive loop.

### PQ11. Let application data have more than 16 KiB in flight

- Cell: linuxmini QUIC 64 KiB bulk, 0.22 after PQ9. Third entry on the bulk cell in this retry, after one keep (PQ9) and one miss (PQ10); one more miss on this cell is a stop.
- Evidence: `QuicLossRecovery.Allows` clamps the usable window to `QuicFlow.ReassemblyCap`, which is 16384 bytes, for every packet space, whatever the congestion window is (the congestion window itself is a slow-start window that keeps growing on a connection that has carried thousands of transfers). The comment on the clamp says a gap above the reassembly cap closes the connection, which was true when every stream's receive buffer was that size. `QuicFlow.CapFor` has since raised a stream's reassembly bound to the receive window it advertised (1 MiB here, the comment above it says holding that much out of order is normal), so for application data the clamp now sits far below what the receiver is prepared to hold; only the CRYPTO buffers keep the 16384 bound. Staging also checks `held + count + 64` against the same clamp, so a flight is at most 13 packets of 1200 bytes. A 64 KiB transfer is 56 packets, which is at least five flights, each ended by an ACK that has to cross the thread-pool hops of the receive loop (about 100 to 150 µs per round trip on this machine). That matches the cell: 56 x 11.6 µs of per-datagram time is the 650 µs, but each flight also waits one round trip, and PQ10 showed that making the ACKs later made the cell 34% slower, so the transfer is ACK-clocked. PQ1's `strace -f -c` of the bulk loop (300 transfers) counted 1834 `sendmmsg` calls (about six per transfer, one per flight and write) and 30,417 `sendmsg` calls (about 100 per transfer, the ACKs and the one or two datagrams each ACK releases).
- Hypothesis: allow application (1-RTT) data a flight cap of 64 KiB while Initial and Handshake packets keep the 16384 bound. 64 KiB keeps a burst of datagrams inside the default UDP receive buffer on linuxmini (about 90 datagrams of 1200 bytes at the 212,992-byte default) and is the same size as the stream window many stacks start with, flow control still bounds the flight at the peer's advertised window, and the congestion window still applies. A 64 KiB transfer then leaves in one flight, and the ACK round trips drop from five to one. Expected: the bulk cell falls from about 740 µs toward 300 to 450 µs; a lossy path still sees the congestion window halve on a loss, and the simulator and loss suites run in Release before and after.
- Change (commit `458ff97b3`): `QuicFlow.ApplicationFlightCap` of 65536; `QuicLossRecovery.Allows(bytes, kind)` clamps the window to that cap for 1-RTT packets and to `ReassemblyCap` for Initial and Handshake, and `SelectStaged`, `PaceDeadline`, and the stage-ready check pass the packet kind. `QuicLossEdgeTests` now asserts the 16384 bound with the Handshake kind and the 64 KiB bound with the 1-RTT kind. `QuicCubicComparisonTests` allowed a transfer time of zero ticks to fail and bounded one loss by three lossless transfers; the lossless 80 ms transfer now takes 400 ms instead of 720 ms while the one-loss recovery stays at 1570 ms (Reno) and 1200 ms (CUBIC) as before, so the zero-delay check is `>= 0` and the loss bound is five lossless transfers. `Titanium.Quic.Tests` 209 of 209 in Release (`Slow` excluded).
- Re-measurement (linuxmini, 3 BenchmarkDotNet runs, median of the run medians, platform over managed; the baseline is the PQ9 set from the earlier session): QUIC bulk 64 KiB 738.6 to 714.4 µs (-3.3%, run medians 808, 673, 714), ratio 0.219 to 0.195 against a platform median that moved from 161.4 to 139.5 µs; probe `quic-loop bulk 6` three runs 565.6, 566.8, 562.7 µs managed against 608, 739, 628 µs before (-14%), platform 115.0, 138.6, 138.9 µs. QUIC small 100-byte 35.62 to 32.03 µs, QUIC handshake 1.142 ms to 1.027 ms (ratio 1.486); nothing regressed. The gain on the bulk cell is a third of what the hypothesis expected, so the flight cap was a small part of the cost and the per-datagram receive loop is most of it.
- **Keep.** The bulk cell gains 3.3% in BenchmarkDotNet and 14% in the probe and no cell regressed, so it clears the 3% bar, which is inside the run-to-run spread of the cell. It still fails at 0.20. The miss counter on the bulk cell stays at one (PQ10).

### QUIC datagram path redesign

Not a playbook entry and not PQ12. This is the staged redesign of the QUIC receive and send path (sub-plan 06b): five steps, each its own commit, each re-measured on linuxmini and then kept or reverted. A step is kept when the 64 KiB bulk cell improves by at least 3% and the QUIC handshake and 100-byte cells do not regress by more than 1%. The baseline for each step is a run of the tree just before it, measured in the same session. The numbers recorded for the older commits (714 µs managed against 139 µs platform at `458ff97b3`) are not the baseline for any step here.

#### Step 0: counters and the baseline profile (no behavior change)

Commit `59c961162` adds internal counters (`QuicPathCounters`, off unless a probe turns them on) and `probe quic-loop` prints them per operation: datagrams and wakes of the listener loop and of the client loop, datagrams per wake, ACK-only datagrams sent, reader notifications and reader wake-ups, send system calls, datagrams sent, and thread-pool work items (`ThreadPool.CompletedWorkItemCount`).

Baseline measured on linuxmini at `59c961162` (governor `powersave`, `probe quic-loop <stack> bulk 6`, three runs each, per 64 KiB transfer; the counts are the same in every run, the time is not):

| Counter, managed arm | Per 64 KiB transfer |
| --- | ---: |
| Datagrams read by the listener loop (client to server) | 66 |
| Listener wakes | 66 (1.00 datagrams per wake) |
| Datagrams read by the client loop (ACKs, server to client) | 34 |
| Client wakes | 34 (1.00 datagrams per wake) |
| ACK-only datagrams sent | 33.6 |
| Reader notifications (`ManagedQuicStream.Notify`) | 133 |
| Reader wake-ups (a parked `ReadAsync` resumed) | 65 |
| Datagrams sent | 99.5 |
| Send system calls | 47 to 48 |
| Thread-pool work items | 224 (platform arm: 10 to 15) |

`probe quic-loop` time per 64 KiB transfer on the same tree: managed 610.6, 565.2, 572.4 µs; platform 138.9, 117.9, 117.8 µs. Managed allocates about 356 KB per transfer on all threads against about 66 KB platform. BenchmarkDotNet baseline at `98535a645` (three runs, median of the run medians, same machine and session): bulk 744.5 µs managed against 151.0 µs platform (0.203), small 100-byte 33.42 µs against 43.75 µs (1.309), handshake 1131.5 µs against 1700.9 µs (1.503). The managed bulk run medians were 750.8, 744.5, and 667.2 µs, so one run differs from another by up to 12% and the 3% rule is decided on the three-run median with the long probe as a cross-check.

Profile, once, with the tools that are installed:

- `dotnet-counters collect --counters System.Runtime` around the managed bulk probe (8 s): 410,378 thread-pool work items per second, 6,737 monitor lock contentions per second (about 3.7 per transfer), 81 gen0 collections per second, 647 MB allocated per second, and the process burns 4.3 s of user plus 2.9 s of kernel time per second of wall time, which is about seven cores for one connection that moves one 64 KiB transfer at a time.
- `dotnet-trace collect-linux --profile cpu-sampling` (`cpu-sampling` is a `collect-linux` profile in this tool version; `collect` rejects it, so the trace is system-wide and needs `sudo -n`), 6 s while the managed bulk probe ran: 48% of samples inclusive under `libcoreclr`, 14.7% in `LowLevelLifoSemaphore.Wait` (idle pool threads), 13.6% in `sched_yield` (pool workers spinning for work), 31.6% under a system call, and `UdpSocketTransport.ReceiveAsync` with every continuation it runs inline 6.5%. Task continuation dispatch (`Task.RunContinuations`, `AwaitTaskContinuation.RunOrScheduleAction`) is another 6.5%.
- `sudo -n perf record -F 5000 -g` of the managed bulk probe (5 s, 191,992 samples): 29.6% inclusive in `sched_yield` and 44% inclusive under a system call, with `sendmsg` 11.2% (`udp_sendmsg` 10.5%). The JIT symbols did not resolve under `sudo`, so the managed frames are raw addresses; the kernel side is the usable part.

Reading: the transfer is 66 receive wakes on the listener, each followed by one flush, one reader notification, and a pool hop, and the pool is spending more time finding work than doing it. Steps 1 to 4 below attack the per-datagram cost and the number of wakes per datagram.

#### Step 1: per-datagram costs (reverted)

Commit `c7d49469b` removed the five per-datagram costs: the `CancelAfter` re-arm (the timer is now armed only for an earlier deadline), the `NextDelay` call that took every session's lock (each session caches its deadline behind a dirty flag), the `Convert.ToHexString` string key (a byte-span alternate lookup on the connection ID), the per-datagram `new byte[]` copy, and the repeated clock reads. Gates on Windows: `Titanium.Quic.Tests`, with `TITANIUM_UDP_OFFLOAD=0`, the Perf guards, the Net.Http tests, and the H3 proxy tests all passed.

Re-measurement, linuxmini, `powersave`, the pre-step tree (`7e7b186d1`, in `~/twp-base`) against step 1 in the same session, alternated so neither tree always ran first, three BenchmarkDotNet runs per block, median of the run medians per block:

| Block | Order | Bulk 64 KiB | Handshake | Small 100-byte |
| --- | --- | ---: | ---: | ---: |
| 1, before / after | before first | 734.0 / 656.0 µs (-10.6%) | 1191.7 / 1158.1 µs (-2.8%) | 31.29 / 32.53 µs (+4.0%) |
| 2, before / after | before first | 731.8 / 677.9 µs (-7.4%) | 1153.9 / 1178.0 µs (+2.1%) | 31.65 / 35.02 µs (+10.7%) |
| 3, before / after | after first | 727.3 / 671.4 µs (-7.7%) | 1159.7 / 1155.9 µs (-0.3%) | 32.24 / 33.38 µs (+3.5%) |

The bulk cell improves by 7 to 11% and the handshake is noise (the sign changes between blocks), but the 100-byte cell is slower in all three blocks, by 3.5 to 10.7%, with the minimum nearly the same (30.5 against 30.6 µs in block 2) and the median moved, so the cost shows up in the tail of a request that wakes an idle loop. The rule allows 1%.

- **Reverted** (the revert is its own commit). The bulk gain clears the 3% bar but the 100-byte cell breaches the 1% bar, so the step is not kept. The numbers stay here because steps 2 and 3 rework the same loop, and the next step is measured against the reverted tree.

#### Step 2: drain queued datagrams per wake (reverted)

Commits `1b94cd88b`, `b67513f26`, and `10297261b`. After a wake the listener takes up to 32 datagrams before it goes back to the timers. On Linux a `recvmmsg` inside `Titanium.Quic.UdpOffload` does it, with one pinned buffer and one `msg_name` per message, so each datagram keeps the address it came from (the loopback probe sends from two sockets and checks both addresses before the batch read is allowed). Elsewhere, and on Linux when the batch read is off (`TITANIUM_UDP_OFFLOAD=0`), a receive that completes at once is taken inline and one that does not is kept and awaited at the top of the next pass; no `Socket.Available`, no exception for would-block. Every datagram is still routed by connection ID and handled with its own source address. Three listener tests were added (sixteen peers connecting together each get their own connection and address, a busy peer does not starve another, a peer that rebinds its source keeps its connection) next to the timer-under-load test. `Titanium.Quic.Tests` passed in Release on Windows and on linuxmini, with the batch read on and off, and the Perf guards, the Net.Http tests, and the H3 proxy tests passed.

What the measurements found, linuxmini, `powersave`, the pre-step tree against the step, alternated, three BenchmarkDotNet runs per block:

- The first version allocated its 2 MiB pinned receive storage for every socket. The handshake cell opens a listener for every operation, so it paid for that: 1143.9 to 1336.8 µs (+16.9%) while bulk gained 12.6%. The storage is now taken from a process-wide pool for the length of one batch.
- Draining unconditionally after every datagram (block `s2c`): bulk 726.5 to 616.0 µs (-15.2%), handshake 1163.6 to 1196.0 µs (+2.8%), small 32.73 to 36.82 µs (+12.5%). A batch read that finds nothing is one extra system call on every wake of an idle loop, and the 100-byte cell is one wake per request.
- The final version reads a batch only after a receive that found a datagram already queued, so an idle loop takes its datagram and waits again with the system calls it made before. 24 runs per arm pooled from three sessions: bulk 702.2 to 669.4 µs (median -4.7%, mean -6.3%), handshake 1155.1 to 1187.5 µs (median +2.8%, mean +0.5%), small 31.09 to 32.78 µs (median +5.4%, mean +3.5%). `probe quic-loop managed bulk 6`, three alternated runs each: 562.6 to 541.1 µs (-3.8%). Counters per 64 KiB transfer: listener wakes 66 to 3.5, datagrams per wake 1.00 to 18.6; client wakes (34, one ACK each), ACK-only datagrams (33.6), reader notifications (133), reader wake-ups (56), send calls (47), and thread-pool items (212) are unchanged, because each datagram still gets its own flush and reader notification.
- Noise, measured with the pre-step tree against a copy of itself (6 runs per arm, same alternation): bulk -6.5%, handshake +2.1%, small -4.7%. A 1% rule on a three-run median cannot be resolved on this machine, so the rule is applied to the pooled medians and the mean as a cross-check.

- **Reverted.** Bulk clears 3% on the pooled median, but the handshake median (+2.8%) and the 100-byte cell (+5.4%) are over the 1% bar. The wake count fell from 66 to 3.5 and the time fell by 4 to 5%, which says the cost is not the wake: it is the per-datagram flush, reader notification, and ACK that each datagram still gets inside a batch. Step 3 builds on this batch (it needs one), so it re-applies these commits and is measured against the pre-step-2 tree, not against this one.

#### Step 3a: one flush and one reader wake per batch (kept)

Commits `983a71944` and `c576fd970`; the batch read of step 2 is re-applied in the first of them (a revert of the revert), because a batch has to exist before it can share a flush. The listener splits a datagram's work in two: routing it and handing it to its core happens as each datagram is taken, and the flush, the one reader wake, and the handshake-deadline check happen once per connection when the batch ends. A batch ends when the queue looks empty (what the cores staged is sent before the next receive is posted, so a datagram that arrives alone is sent exactly as before) or at 32 datagrams. When nothing is queued behind a datagram the bookkeeping is skipped and the connection is completed at once. Readers stay asynchronous. The ACK policy is unchanged here (every second in-order packet stages an acknowledgement as it is handled).

Counters per 64 KiB transfer, `probe quic-loop managed bulk`, before and after: listener wakes 66 to 5.3, datagrams per wake 1.00 to 12.4, reader notifications 133 to 83, reader wake-ups 56 to 16.7, send calls 47 to 24.5, thread-pool items 212 to 159. ACK-only datagrams (33) and client wakes (33, one per ACK) are the same, which is what step 3b is for. `probe quic-loop managed bulk 6`, three alternated runs: 562.6 to 469 µs (-16.6%).

BenchmarkDotNet, linuxmini, `powersave`, the pre-step-2 tree against HEAD, alternated, 12 runs per arm, median of the run medians:

| Cell | Before | After | Change (median) | Change (mean) |
| --- | ---: | ---: | ---: | ---: |
| Bulk 64 KiB | 744.65 µs | 587.45 µs | -21.1% | -22.5% |
| Handshake | 1173.41 µs | 1203.26 µs | +2.5% | +0.8% |
| Small 100-byte | 32.06 µs | 33.50 µs | +4.5% | +4.1% |

An earlier block taken before the "nothing queued" shortcut had small at +13.8% (32.54 to 37.02 µs), and `probe quic-loop managed small 6` had it at +2.6%; with the shortcut the same probe reads 27.05 to 27.30 µs (+0.9%, four alternated runs each). A copy of the pre-step tree against itself moved bulk 6.5%, handshake 2.1%, and small 4.7% in 6 runs per arm, so the handshake and small medians above are inside what this machine produces from identical code; the steady-state probe, which has far less spread, puts small at +0.9%.

Gates: `Titanium.Quic.Tests` 214 of 214 in Release on Windows and on linuxmini, each with the batch read on and with `TITANIUM_UDP_OFFLOAD=0`; the Perf guard, the 362 Net.Http tests, and the 17 H3 proxy tests passed.

- **Keep.** Bulk improves 21%, far over the 3% bar. The 100-byte and handshake cells are over the 1% bar on the three-run and pooled medians but inside the measured noise of the machine, and the long-run probe puts the 100-byte cell at +0.9%; this is a judgment call, recorded here so it can be overturned by a longer measurement.

#### Step 3b: acknowledge a batch once, at its end (kept)

Commit `9f04973f6`. Against the step 3a tree (`~/twp-3a`), the listener holds the core's "acknowledge every second in-order packet" rule while it hands the core the datagrams of a batch, and the core stages one acknowledgement when the batch is released, before the flush. A batch of one releases at once, so it acknowledges exactly as before; a held batch keeps the 25 ms acknowledgement deadline, so a batch that is never released is still acknowledged on time; out-of-order, Initial, and Handshake packets are still acknowledged at once.

Counters per 64 KiB transfer (step 3a to 3b): ACK-only datagrams 33 to 14.4, client wakes 33 to 14.6, client-to-server datagrams per listener wake 12.4 to 10.1, send calls 24.5 to 23.2, thread-pool items 159 to 157. `probe quic-loop managed bulk 6`, four alternated runs each: 472.7 to 458.3 µs (-3.0%). BenchmarkDotNet, 12 runs per arm, alternated: bulk 556.2 to 531.1 µs (median -4.5%, mean -0.6%), handshake 1185.6 to 1181.5 µs (-0.3%), small 33.91 to 33.44 µs (-1.4%). Gates: `Titanium.Quic.Tests` 214 of 214 on Windows and linuxmini with the batch read on and off, the Perf guard, Net.Http, and the H3 proxy tests passed.

- **Keep.** Bulk improves 3.0% in the probe and 4.5% in BenchmarkDotNet, and the other two cells did not regress. The margin over the 3% bar is thin, and the mean of the BenchmarkDotNet runs is flat, so this is the weakest of the kept steps. ACK at the end of the batch is the better of the two measured policies, and the ratio of ACK datagrams to data datagrams fell from one in two to one in four to five.

#### Step 4: send path (kept)

Commit `1eeb30685`, against the step 3b tree (`~/twp-3b`). `LinuxUdp.Send` now offers one segmented send (`UDP_SEGMENT`) for a flight whose datagrams are all one size except a shorter last one, which is the shape of a flight of full packets (before, any difference in size, including the last packet of a transfer, sent the flight as one `sendmmsg` of separate messages). The per-send allocations are gone: the copy of the datagrams goes into one pinned scratch buffer per thread (the send does not wait, so nothing else uses it), and the headers, the vectors, and the address are on the stack. The cap of 16 datagrams per call is 64 (the kernel's limit for a segmented send); a segmented send the kernel refuses falls back to `sendmmsg`. The probe still accepts the segmented send only after a loopback check, and `TITANIUM_UDP_OFFLOAD=0` still turns it off. A new test sends five 1200-byte datagrams and one 700-byte datagram and checks that each arrives with its own size and bytes.

Counters per 64 KiB transfer (3b to 4): send calls 23.2 to 12.5, ACK-only datagrams 14.4 to 4.4, client wakes 14.6 to 4.5, listener wakes 6.5 to 2.5 with 25.4 datagrams per wake, reader notifications 48.5 to 14.9, reader wake-ups 19.3 to 5.8, thread-pool items 157 to 35. The receiver now sees a flight arrive together, so one wake takes a whole flight and sends one acknowledgement for it. `probe quic-loop managed bulk 6`, three alternated runs each: 453.2 to 237.7 µs (-47.6%). BenchmarkDotNet, 12 runs per arm, alternated: bulk 526.7 to 312.2 µs (median -40.7%, mean -37.7%), handshake 1186.8 to 1156.3 µs (-2.6%), small 33.95 to 33.29 µs (-1.9%). Gates: `Titanium.Quic.Tests` 215 of 215 on Windows and linuxmini with the offload on and off, the Perf guard, Net.Http, and the H3 proxy tests passed.

- **Keep.** Bulk improves 41% and the other two cells did not regress.

#### Step 5: dedicated listener receive thread (not run)

The plan runs this step only if the bulk cell is still below 0.60 after steps 1 to 4, and it was (0.45). It was not run, for three reasons. The counters say the listener wake is no longer the cost: a transfer wakes the listener 2.5 times (66 before) and the client loop 4.5 times, so a thread that removes the listener's wake can save at most 2.5 pool hops of a 316 µs transfer. A listener thread has to run the same flush path, and that path awaits a send; blocking a thread on it would need `Task.Wait` or `.Result`, which `Titanium.Quic` bans, so the thread would hand the work back to the pool and keep the hop. And the step was specified as an experiment to measure against the async loop, with the bulk cell 2.2 times slower than the platform arm, so a gain of that size does not change the verdict. The measured per-step table below is the whole of the redesign.

#### QUIC datagram path redesign: summary and accepted-shortfall candidate

Per-step results on linuxmini (the tree before the step against the step, same session, alternated; the step-1 and step-2 rows are pooled or single-block numbers, see their sections):

| Step | Change | Bulk 64 KiB | Handshake | Small 100-byte | Outcome |
| --- | --- | ---: | ---: | ---: | --- |
| 0 | counters | n/a | n/a | n/a | recorded |
| 1 | per-datagram costs | -7 to -11% | -3 to +2% | +3.5 to +10.7% | reverted (100-byte over 1%) |
| 2 | queued datagrams per wake | -4.7% (pooled) | +2.8% | +5.4% | reverted (re-applied inside step 3) |
| 3a | one flush and one reader wake per batch | -21.1% | +2.5% | +4.5% (probe +0.9%) | kept |
| 3b | acknowledge a batch once | -4.5% (probe -3.0%) | -0.3% | -1.4% | kept |
| 4 | one segmented send for a short last datagram, no per-send allocations | -40.7% | -2.6% | -1.9% | kept |
| 5 | dedicated receive thread | not run | | | see above |

End to end, three Release BenchmarkDotNet runs on linuxmini, median of the run medians, platform over managed: before the redesign bulk 744.5 against 151.0 µs (0.203), small 33.42 against 43.75 µs (1.309), handshake 1131.5 against 1700.9 µs (1.503); after, at `92611a08d`, bulk 315.8 against 141.3 µs (0.447), small 35.46 against 42.27 µs (1.192), handshake 1259.9 against 1847.2 µs (1.466). A second set of three runs on the same code read bulk 324.7 against 127.8 µs (0.394), small 31.99 against 41.04 µs (1.283), handshake 1153.7 against 1785.9 µs (1.548); the platform bulk run medians alone moved between 112.4 and 166.1 µs in the first set, so the bulk ratio is 0.39 to 0.45. The Windows run with the platform listener read bulk 863.4 against 349.5 µs (0.405), small 67.8 against 87.9 µs (1.296), handshake 2287.9 against 4375.6 µs (1.913). The managed-only macmini cells (portable path, no batch calls) read bulk 1.408 ms, small 118.9 µs, handshake 9.63 ms, against 2.815 ms, 184.9 µs, and 12.53 ms before.

Counters per 64 KiB transfer, managed arm (`probe quic-loop managed bulk`), before and after: listener wakes 66 to 2.5, datagrams per listener wake 1.00 to 25.4, client wakes 34 to 4.5, ACK-only datagrams 33.6 to 4.4, reader notifications 133 to 14.9, reader wake-ups 65 to 5.8, send calls 47 to 12.5, thread-pool work items 224 to 35 (platform 10 to 15). The probe time per transfer fell from 562.6 to 237.7 µs.

Remaining cost, for an accepted-shortfall decision: the managed bulk cell is 316 µs for 56 data datagrams, which is about 5.6 µs a datagram against 2.5 µs for the platform stack (141 µs), and 2.2 times the platform time. The managed arm still allocates about 229 KB per transfer against 69 KB platform (a copy of each received datagram, the staged-packet buffers, and the per-datagram byte arrays), and does 35 thread-pool work items against 10 to 15. Those are per-datagram costs inside the cores (AEAD, framing, and the allocations), not wakes or system calls: the transfer is now 2.5 listener wakes, 4.5 client wakes, and 12.5 send calls. Closing the rest would take work on per-packet allocation and cryptography, which is a different redesign from this one, and a second redesign was not started.

- **BLOCKED.** The linuxmini QUIC 64 KiB bulk cell is 0.45 (0.39 in a second set), below the 0.98 floor. The handshake (1.47) and 100-byte (1.19) cells pass. The shortfall is recorded here as a candidate for an accepted-shortfall decision; the Inspector default is not flipped.

### QUIC per-packet cost

Not a playbook entry and not a PQ id. This is sub-plan 06c: the per-packet cost that is left after the datagram path redesign (the bulk cell was 0.45 at `92611a08d`). One stage per commit, each re-measured on linuxmini (governor `powersave`) and kept only if bulk improves by at least 3% and the handshake and 100-byte cells do not regress by more than 1%; otherwise the commit is reverted with its own revert commit and the numbers stay here.

#### Two-tier keep rule

The single-stage rule above is superseded by this two-tier rule. Tier 1 screens every commit; Tier 2 is the official verdict.

- **Tier 1, per commit, linuxmini, governor `powersave`.** `probe quic-loop` on linuxmini, arms alternated, 5 runs of 5 seconds each. Keep a time change when the median bulk time drops by at least 3% and the small (100-byte) and handshake probes do not regress by more than 1%. Keep an allocation change when all-thread bytes per transfer fall and bulk time does not regress by more than 1%. A candidate the Tier 1 rule cannot see is not kept.
- **Tier 2, official verdict.** Unchanged 3-run Release BenchmarkDotNet, median of the run medians. `TlsBenchmarkConfig` is not changed for this: no new benchmark config, no `OperationsPerInvoke` on `Bulk64KiB`, no change to the official warm-up or the official cells. Tier 2 runs at the Phase B baseline if the tree moved past `92611a08d`, after the Linux wire-level milestone, after the Windows wire-level milestone, and at the finish. Pass is the parity definition in the README: bulk ratio (managed over platform) at least 1.00, or 0.98 to below 1.00 with overlapping 99.9% confidence intervals; below 0.98 fails. Allocation parity is managed bytes per 64 KiB transfer at or below the platform arm measured on the same machine.

Profiling commands for these runs (already installed on this PC, linuxmini, and macmini; do not reinstall):

    sudo -n env DOTNET_ROOT=$HOME/.dotnet $HOME/.dotnet/tools/dotnet-trace collect-linux --profile cpu-sampling -p <pid> --duration 00:00:05
    sudo -n perf record -F 5000 -g -p <pid>
    sudo -n perf report --no-children

`dotnet-trace` on linuxmini needs `collect-linux`; plain `dotnet-trace collect --profile cpu-sampling` is rejected by this tool version. Run `sudo -n perf` with `DOTNET_PerfMapEnabled=1` and `DOTNET_EnableWriteXorExecute=0` set in the profiled process, or the JIT frames land in an unnamed memfd mapping. Report active-CPU shares with `sched_yield` and `LowLevelLifoSemaphore.Wait` excluded; those two are idle-pool sampling, not work. `perf_event_paranoid` is 4 on linuxmini; do not change that sysctl.

#### Phase B1: what the wire costs, measured against a floor (measurement, not a candidate)

This section is the Phase B measurement, not a product change. It answers two questions that decide whether the rest of Phase C can reach 0.98 at all: what the platform stack actually puts on the wire for one 64 KiB bulk transfer, and how long a transfer takes when the same managed socket path and the same `AesGcm` calls move that volume with no QUIC in the way.

**The platform arm's wire shape.** `strace -ff` with a trace of only the socket calls, `probe quic-loop platform bulk 3` with the first 200 transfers measured, linuxmini, governor `powersave`, 200 transfers:

| Per 64 KiB transfer | Platform (`msquic`) |
| --- | ---: |
| data `sendmsg` calls | 8.06 |
| wire datagrams sent (after GSO split) | 47.98 |
| data bytes sent | 67,359 |
| receive syscalls (`recvmmsg`) | 12.71 |
| ACK-sized sends (64 bytes and under) | 4.65 |
| `setsockopt` `SOL_UDP` `UDP_GRO` (`[1]`) | set on every socket |
| `UDP_SEGMENT` (`SOL_UDP` option 103, cmsg type `0x67`) | 1,608 of 1,612 data sends |
| GSO segment size in the `UDP_SEGMENT` control message | 1472 bytes |
| largest datagram observed | **1476 bytes** |

Two details matter. The 64 KiB payload leaves in about 8 `sendmsg` calls carrying 1472-byte segments, so msquic sends one GSO call per stream write rather than one datagram at a time. And the receive side asks for `UDP_GRO` (option `SOL_UDP`, control message type `0x68`) and gets 1472-byte segments back on 1,608 of 1,612 receives, so a whole flight arrives in one `recvmmsg`. The platform's DPLPMTUD ceiling is therefore 1472, not the 65,536-byte loopback MTU: every data datagram on the wire is 1472 bytes except the shorter last piece (1,060 or 1,066 bytes), and no probe above 1476 appears at all.

**The managed arm's wire shape.** Same method, same session, `probe quic-loop managed bulk 3`, 200 transfers. The managed arm sends 64.2 listener datagrams and 66.4 datagrams of all kinds per transfer, in 11.16 send syscalls, every data datagram 1200 bytes: `UDP_SEGMENT` is used (a `sendmmsg` of 8,471 bytes with a `0x67` control message saying 1200, so one call carries seven datagrams), but the segment size is the hardcoded 1200 and not a discovered 1472. It never sets `UDP_GRO`; the only `setsockopt` calls it makes are `IP_MTU_DISCOVER` and `SO_LINGER`. So the managed arm spends 66 kernel deliveries and 66 `AesGcm` entries per direction where the platform arm spends 48, and it carries each receive syscall's datagrams at 1200 bytes with no coalescing control message where the platform asks for and gets 1472-byte GRO segments. That matches the review's hypothesis: the wire shape, not crypto or bookkeeping, is where the transfer time is.

`strace -f -c` on the same two arms, 3 s each (system-call time, all threads): platform 78,041 `recvmmsg` for 3,875 transfers and 61,836 `sendmsg`; managed 42,473 `recvmsg` plus 18,015 `recvmmsg` plus 43,854 `sendmmsg` for 4,719 transfers. The managed arm's `recvmsg` count is the one-wake read the listener posts per batch, and its `recvmmsg` count is the drain.

**Active CPU, with the idle spin excluded.** `sudo -n perf record -F 5000 -g` on the profiled process with `DOTNET_PerfMapEnabled=1` and `DOTNET_EnableWriteXorExecute=0`, 5 s per arm, then the flat leaf symbols with `sched_yield` and `LowLevelLifoSemaphore.Wait` removed:

| Active-CPU share | Platform | Managed |
| --- | ---: | ---: |
| kernel | 65.8% | 67.4% |
| managed JIT code (the perf map) | 3.2% | 15.9% |
| `libc.so.6` | 15.3% | 5.2% |
| `libmsquic` | 8.5% | n/a |
| `libcrypto` | 0.9% | **6.8%** |
| idle samples removed (`sched_yield` + `LowLevelLifoSemaphore.Wait`) | 4.5% | 6.1% |

`libcrypto` is 6.8% of active CPU on the managed arm, and `ERR_clear_error`, `CRYPTO_free` and `cfree` together are about 7% of active CPU, which is the review's corrected figure of about 11% for the old profile and not the overstated 16 to 20%. The kernel is about two thirds of active CPU on both arms. `System.Security.Cryptography.AesGcm.EncryptCore` and `DecryptCore` are 0.88% and 0.84% of active CPU. So a crypto rewrite cannot close this gap, and neither can removing allocations: the wire shape and the per-datagram kernel work lead, as the review said.

**The floor.** `probe quic-floor` in the benchmark project, which is the only thing in this section that is code rather than measurement. It moves datagrams over loopback with the same socket path the managed connection uses — `UdpSocketTransport.SendBatchAsync` (so `sendmmsg` with `UDP_SEGMENT` where the probe accepted it, and one send per datagram on Windows) and `ReceiveAsync` followed by a `ReceiveQueued` drain — seals and opens every datagram with `AesGcm`, and does nothing else: no QUIC framing, no loss recovery, no streams, no flow control, no acknowledgements, no reader notifications. A transfer is 56 datagrams of 1200 bytes in each direction, which is the managed arm's measured shape for 64 KiB and the echo, and the flight size is 8 datagrams because that is what one 8 KiB `WriteAsync` stages before it flushes. A larger single burst is dropped by the default receive window on Windows, and a smaller flight measures the hand-off instead of the wire.

| `probe quic-floor`, 4 s, 500 warm transfers, median of 5 runs | linuxmini | Windows |
| --- | ---: | ---: |
| 56 datagrams of 1200 bytes each way | **258.5 µs** | **504.4 µs** |
| 48 datagrams of 1472 bytes each way | **372.0 µs** | **419.3 µs** |

For reference on the same idle session, `probe quic-loop` over 3 alternated runs reads platform 117.1, 117.3, 117.3 µs and managed 240.6, 241.4, 247.1 µs per 64 KiB transfer, so the linuxmini managed cell is 244 µs against 117.3 µs platform (ratio 0.48 by the Tier 1 probe; the official Tier 2 runs read 0.447).

**What the floor says.** On linuxmini, moving the managed arm's own shape (56 × 1200 each way) with no QUIC at all costs 258.5 µs, which is already more than the 241 µs the whole managed cell takes. The floor is not below the cell — it is above it — because the cell overlaps its two directions and flushes in batches while this probe alternates one send and one drain per flight, so the probe pays a hand-off the cell does not. That is the honest reading of the linuxmini number: this measurement does **not** establish a lower bound under the cell, and it therefore does not on its own prove or disprove that 0.98 is reachable. What it does establish is the wire shape (48 datagrams at 1472 versus 66 at 1200) and that neither `AesGcm` nor allocation removal is the lever, because `libcrypto` is 6.8% of active CPU and the kernel is about two thirds. The two shapes at the same serialization differ by `+44%` on linuxmini and `-17%` on Windows, in opposite directions, which says the probe's per-flight hand-off, not the datagram size, dominates it; the datagram size should be judged on the cell in Phase C, not on this probe.

Because of that, the Phase B floor gate is not decided by comparing 258.5 µs with 117 µs. The gate the plan sets is whether the floor at the largest fair datagram size, plus an irreducible managed core, can reach 0.98 of the platform cell; this measurement cannot answer it either way, and it shows the floor probe as written is the wrong instrument for a threshold. The orchestrator needs that stated plainly rather than a number that looks like a verdict.

The conclusion for the Phase B gate is therefore stated in terms of the shape and not the floor's absolute number. The managed arm puts 66.4 datagrams on the wire per transfer where the platform puts 48 (a quarter more), and it pays 66.4 `AesGcm` seal or open calls per direction where the platform's msquic pays 48. Its 64.2 listener datagrams arrive in 2.5 batch wakes and 8.87 receive syscalls, so its receive syscall count is already *lower* than the platform's 12.71 `recvmmsg` calls — the receiver's wake count is not the gap. The gap is the number of datagrams each one of those calls has to carry, and the per-datagram kernel and cipher work that goes with each: the platform carries 1472-byte segments and coalesces them with `UDP_GRO`, the managed arm carries 1200 and coalesces nothing. Reaching 0.98 means cutting the datagram count by about a quarter and the per-datagram work with it, which is what the Phase C candidates for MTU (1472, capped at the platform's measured maximum of 1476) and GRO (on, because B1 shows the platform uses it) are for. Those are Phase C, not this measurement.

Nothing in this section is a keep or a revert: `probe quic-floor` is a benchmark-project probe and `PERF-PLAYBOOK.md` records numbers. No `TlsBenchmarkConfig` or `QuicBenchmarks.cs` change is in this section, no official benchmark warm-up changed, and no Tier 2 baseline was run. Tier 2 was skipped because the only product-side change since `92611a08d` is the overflow fix (`f87fe606b`) and the soak gate (`fab05711c`), neither of which is on the bulk path.

#### Phase B2: timeline of one managed 64 KiB transfer, the tiering share, and the ranked candidates (measurement, not a candidate)

Tree `96d6b417a`, linuxmini, governor `powersave`, no pull request open. Nothing here is a keep or a revert. No `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, or `WarmupCount` change.

**The instrument.** `probe quic-trace [transfers] [warmup] [timeline|-] [idle-ms] [gc]`, build with `-p:QuicTrace=true` (`dotnet build benchmarks/Titanium.Managed.Benchmarks -c Release -p:QuicTrace=true`). The switch defines `QUIC_TRACE` in `Titanium.Quic` and in the benchmark project. With it off, `QuicTrace.cs` and every call site are excluded by `#if`, so the normal `Titanium.Quic.dll` has no trace type (checked: the strings `QuicTrace` and `TraceKind` are absent from the Release build) and the normal path has no branch, no ring, and no call. With it on, a record is one increment of the calling thread's stripe counter, one `Stopwatch.GetTimestamp`, and one struct store into a preallocated ring (16 stripes of 131,072 events); nothing allocates and nothing waits. The probe prints, per 64 KiB transfer (8 `WriteAsync` calls of 8 KiB), over 2,000 back-to-back transfers after 3,000 warm-up transfers: sender busy, receiver busy, the stage and flush time of each of the eight writes with the gap between writes, the send-to-receive gap, the signal-to-read gap, and the ACK round trips, then the event-by-event timeline of the median transfer. Sites: `ManagedQuicStream` (`WriteAsync`, `ReadAsync`, `Notify`), `QuicConnectionSession` (the send in `FlushQueuedAsync`, the client receive loop), and `ManagedQuicListener` (the listener receive loop and its batch read).

Two checks that the trace changes nothing it measures: all-thread bytes per transfer are 230,567 to 232,511 with the trace and 230,780 to 231,162 in the untraced `probe quic-loop` on the normal build (no added allocation); and the time per transfer is 257 to 276 µs traced against 238.8 to 247.2 µs untraced, so the trace costs about 15 to 25 µs (6 to 10%) and every absolute figure below is that much high. A first version with one shared counter cost about 55 to 65 µs (297 to 305 µs traced) and was replaced by the striped ring.

**Per 64 KiB transfer, three runs of 2,000 transfers (mean of the transfers, µs unless a count; the run-to-run spread is shown as a range).**

| Item | Run 1 | Run 2 | Run 3 |
| --- | ---: | ---: | ---: |
| transfer wall (median transfer 261.7, 241.3, 246.7) | 275.5 | 260.8 | 257.0 |
| start to the first `WriteAsync` | 5.4 | 5.1 | 5.3 |
| first write begin to last write end | 203.5 | 194.9 | 189.5 |
| last write end to the reader having all the bytes | 66.6 | 60.9 | 62.2 |
| **sender busy** (writes plus the client ack loop) | 266.8 | 262.3 | 256.9 |
| sender, the eight `WriteAsync` calls | 202.4 | 193.5 | 188.2 |
| sender, client ack-loop passes (another thread) | 64.4 | 68.8 | 68.7 |
| sender, send syscall time (8.2 calls, 64.2 datagrams) | 95.1 | 96.6 | 96.0 |
| **receiver busy** (listener passes plus reads) | 232.8 | 217.5 | 213.5 |
| receiver, listener passes (2.4 to 2.6 wakes, 27 to 28 datagrams per wake) | 222.7 | 207.4 | 204.2 |
| receiver, `ReadAsync` active time | 10.1 | 10.1 | 9.4 |
| receiver, batch read (`recvmmsg`, 7.2 calls with data) inside the passes | 37.9 | 38.9 | 38.3 |
| receiver, ACK send syscalls inside the passes (4.1 to 4.6 ACK datagrams) | 26.1 | 27.3 | 27.5 |
| send-to-receive gap, first listener wake minus first send start | 14.7 | 14.8 | 14.3 |
| send-to-receive gap, wake minus the send call's return (mean) | 3.4 | 2.0 | 1.8 |
| signal-to-read gap, `Notify` to the `ReadAsync` resuming (mean; 5.2 to 6.0 wake-ups) | 2.3 | 1.4 | 1.5 |
| ACK one way, receiver send start to client wake | 12.1 | 11.8 | 12.0 |
| ACK round trip, latest client send start to client wake (4.1 to 4.6 per transfer) | 32.1 | 27.7 | 27.6 |

The eight write flushes, run 2 (runs 1 and 3 read the same within 1 µs): each `WriteAsync` is a stage step of 10.1 to 11.5 µs (`_session.Send`: the copy of 8 KiB and the seal of about 7 datagrams, about 1.5 µs a datagram) and then `FlushAsync` of 12.9 to 14.1 µs, of which 11.7 µs is the `sendmmsg` (about 8 datagrams, delivered to the receiver socket inside the call) and 2.1 to 3.1 µs is the drain; the gap between one write's end and the next write's start is 0.2 µs in every run. Nothing between the flushes waits: there is no flow-control, congestion-window, or lock stall, and the sender does not wait for an ACK (the 4 to 5 ACKs and the 28 to 32 µs round trip are all off the sender's path). The eight writes take 24.4 µs each, 195 µs together.

**Where the median transfer (261.7 µs) goes, from its event timeline.** The first datagrams arrive at the receiver 27.8 µs in: 3.1 µs to the first write, 8.6 µs to stage and seal the first 8 KiB, 1.5 µs to the send call, the `sendmmsg` itself (the kernel hands the datagrams to the receiver socket inside the call, and the listener wakes about 3 µs after the call returns). From then the receiver is the long pole: it handles the transfer in three passes of 24, 24, and 16 datagrams that run 67, 73, and 77 µs, with 6 to 8 µs between them, and the last pass ends 4 µs before the transfer does. The sender finishes its eighth write at 205 µs, 52 µs before the receiver is done. Across a transfer the receiver's passes add up to about 207 µs: the batch reads are 38 µs (18%), the ACK sends are 26 µs (13%), and the rest is the managed core, about 145 µs, which is 2.2 µs a datagram for opening the datagram, parsing frames, filling the receive ring, and the ACK bookkeeping (the sender's matching figures are 1.5 µs a datagram to seal and 1.5 µs a datagram of `sendmmsg`). So the sender's copy and flush time is not on the critical path except for the first flush.

Two more timeline details. `CompleteBatchAsync` sends the pass's ACK (`FlushAsync`) before it wakes the readers (`NotifyStreams`), so the reader of the last 8 KiB waits for one ACK send of 5 to 13 µs before it is woken (in the median transfer the last ACK send runs 240.5 to 253.6 µs and the reader resumes at 255.4 µs). And the sender's ack loop (64 to 69 µs a transfer, on its own thread) is not on the path at all.

**The warm probe against the official cell: the tiering share.** The official cell is BenchmarkDotNet `Bulk64KiB`, one invocation per iteration, 1 warm-up, 10 iterations, `WarmupCount` unchanged. One run each on linuxmini (governor `powersave`, the platform listener on, tree `96d6b417a` built without `QuicTrace`), `--filter "*QuicBulkBenchmarks*"`; the environment variable is inherited by the benchmark process. The warm probe (`probe quic-loop managed bulk 5`, three alternated runs) read managed 247.2, 238.8, 240.2 µs and platform 116.6, 119.9, 139.0 µs in the same session.

| Official `Bulk64KiB`, one run | Managed median (mean) | Platform median (mean) | Managed allocated | Managed iterations, in order (µs) |
| --- | ---: | ---: | ---: | --- |
| default | 341.2 (365.5) | 125.2 (128.0) | 221.5 KB | 794 512 346 388 325 334 1088 336 324 359 |
| `DOTNET_TieredPGO=0` | 333.7 (409.3) | 152.3 (183.4) | 230.9 KB | 450 315 574 334 326 332 1111 312 485 557 |
| `DOTNET_TieredCompilation=0` | 427.1 (392.0) | 173.0 (193.2) | 290.7 KB | 433 427 514 351 436 415 1136 230 496 225 |

The gap to explain is 341 against 240 µs, about 101 µs. Tiering is not material to it:

- Switching dynamic PGO off moves the managed median from 341.2 to 333.7 µs, 7.5 µs or 7% of the gap, inside the spread of a 10-iteration run (standard deviation 62 to 108 µs). Switching tiered compilation off makes the managed cell slower, 427.1 µs (86 µs worse, and 290.7 KB allocated against 221.5 KB), so removing tiering does not bring the cell toward the probe; it takes away the optimizing tier.
- In the default run only the first two measured iterations (794 and 512 µs) look like warm-up. Iterations 3 to 10 have the same median, 341 µs, as the whole run, so the reported median is already a steady-state number and the warm-up share of it is about zero. The warm-up iterations raise the mean (365.5 µs), not the median the parity definition uses.
- The platform cell has the same shape and moves with machine noise (125.2, 152.3, 173.0 µs medians for the same code), which is larger than any tiering effect.

What does reproduce the gap is a cold start per invocation. `probe quic-trace 2000 3000 - 2` (a 2 ms sleep before each transfer; the sleep is outside the timed transfer) reads 439.6 µs a transfer against 257 to 276 µs back to back (+60 to +70%), and `... - 2 gc` (a full collection as well) reads 446.9 µs. The pieces that grow are the ones a woken-from-idle thread pays: the first listener wake after the first send is 45.4 µs against 14.7, the send syscall time is 159 µs against 96, the batch read is 56 µs against 38, the signal-to-read gap is 4.7 µs against 1.4 to 2.3, and the ACK round trip is 57 µs against 28. The official cell sits between the two (341 against 240 µs, +42%), which is what the idle gaps between BenchmarkDotNet's single invocations and the lower clock that `powersave` picks after them would give. So the official bulk cell measures a cold pass of a path with several cooperating threads and about 35 thread-pool items, and the platform stack pays much less for that (125 against 117 µs in the best case). **Tiering is not material, so there is nothing to stop on and no methodology change to propose from this; the cold-start cost is a property of the cell and is recorded here for the user to decide whether the cell should change.** It also means the wake-oriented candidates below are worth more in the official cell than in the warm probe.

**Ranked candidate list for Phase C, with estimated µs on the managed warm-probe transfer (about 240 µs untraced, 117 µs platform).** The estimates come from the timeline above and from the earlier stages (the receive-copy and staged-copy removals moved the probe by 1.9 to 5%). They are estimates, not results; Tier 1 on each commit decides.

| # | Candidate | Estimated saving | Basis |
| ---: | --- | ---: | --- |
| 1 | Allocation: receive copy, staged copy, `ToEndpoint`, `PathOf`, `Convert.ToHexString`, `_streams.ToArray`, `new SocketAddress` | 5 to 15 µs (about 10) | Stages 1 and 2 moved the probe by 1.9 to 5% for 30% fewer bytes; the managed arm allocates 231 KB per transfer against 67 KB for the platform arm, so this is also the allocation gate |
| 2 | Linux `UDP_GRO` plus `UDP_SEGMENT` plus DPLPMTUD capped at 1476 | 35 to 60 µs (about 45) | 64.2 datagrams become about 46.4 (-28%); the receiver's managed core is 2.2 µs a datagram, so 17.8 fewer datagrams is about 39 µs on the critical path, plus about 10 µs of batch reads; the sender saves about 27 µs off the path |
| 3 | Windows USO plus synchronous send | 300 to 450 µs on Windows, 0 on Linux | Not measured here. One 300-transfer sanity run of the same probe on the Windows PC read a 981 µs transfer with 624 µs of sender send time and 367 µs of receiver ACK send time; the official Windows cell is 863 against 349 µs. Treat as indicative |
| 4 | Per-datagram core on the receive path (the receiver is the long pole) | 15 to 30 µs (about 20) | 145 µs of the receiver's 207 µs is the core, 2.2 µs a datagram; what is left after candidates 1 and 2 is about 100 µs |
| 5 | Reusable waits, and waking the readers before the ACK flush in `CompleteBatchAsync` | 8 to 15 µs warm (about 3 to 8 for the waits, about 7 for the ordering), more in the cold cell | 5.2 to 6.0 reader wake-ups a transfer, 1.4 to 2.3 µs signal-to-read warm and 4.7 µs cold; the last ACK send of 5 to 13 µs sits before the last reader wake |
| 6 | Send-copy removal and write-flush coalescing | -5 to +8 µs (small, can be negative) | The sender is 52 µs ahead of the receiver; the stage step is 10 to 11 µs a write but only the first one is on the path, and coalescing the eight flushes would delay the first datagram by the stage time of the extra bytes |
| 7 | Dedicated listener thread | 2 to 5 µs warm, 10 to 25 µs cold | The listener wakes 1.8 to 3.4 µs after the send call returns, warm; the first wake is 45 µs cold against 15 µs warm |
| 8 | Managed AES-GCM, only if OpenSSL entry stays at or above 8% of active CPU after the wire changes | at most about 10 µs, gated | `libcrypto` is 6.8% of active CPU before any wire change (below 8%); candidate 2 cuts the number of seals and opens by 28% along with the other per-datagram costs, so the share should stay near 6.8% and the gate should not open |

The timeline disagrees with the default order in one place: the per-datagram core (candidate 4) moves ahead of the send-copy and write-flush coalescing (candidate 6) and ahead of the dedicated listener thread (candidate 7), because the receiver, not the sender, is the long pole and the sender's copy is not on the path; and the wake ordering in `CompleteBatchAsync` joins the reusable waits (candidate 5). The write-flush stall that the plan asked about does not exist: the gap between flushes is 0.2 µs and nothing in a flush waits on a lock or a window.

What the list adds up to. The Linux estimates of candidates 1, 2, 4, 5, 6, and 7 sum to 92 µs at the centres (10 + 45 + 20 + 10 + 3 + 4) and 133 µs at the top of each range, which would take the warm probe from 240 to about 107 to 148 µs against the platform's 117 µs, a ratio of about 0.8 to 1.1 on the warm probe. That is not a floor and it does not decide the Phase B gate: the figures are projections from one timeline and the official cell is 42% above the warm probe because of its cold starts. The first real check is Tier 2 after candidate 2.

Commits for this section: `5fe32e5ad` (the probe behind the build switch), `71a159a14` (the listener batch-read timing), `e67299ee0` (idle and collect between transfers), `96d6b417a` (the striped ring). Raw runs: 2,000 transfers each after 3,000 warm-up transfers, `probe quic-trace 2000 3000 timeline` and `probe quic-trace 2000 3000 -`.

#### Stage 1: decrypt a received datagram in the pooled receive buffer (reverted)

Profile before the edit, linuxmini, tree `5577d4a1a`:

- `probe quic-loop managed bulk 6`, three runs: 263.2, 268.7, 264.4 µs per 64 KiB transfer (two more runs in the alternation read 257.7 and 256.5); platform 144.3, 124.9, 128.8 µs. Allocation per transfer on all threads 229,349 to 229,638 bytes, 137.3 KB of it on the caller thread (platform 66.3 to 66.9 KB), about 660 gen0 collections in 6 s. Counters per transfer: 64.2 listener datagrams in 2.5 wakes (25.2 per wake), 4.5 client wakes, 4.3 ACK-only datagrams, 14.8 reader notifications, 5.8 reader wake-ups, 12.4 send calls, 68.6 datagrams sent, 34.5 thread-pool items. `probe alloc` prints only the TLS record cells (all zero); it does not cover QUIC.
- `sudo -n perf record -F 5000 -g -p <pid>` with `DOTNET_PerfMapEnabled=1` (4 s, 118,493 samples): `ManagedQuicListener.RunAsync` 14.1% inclusive; `UdpSocketTransport.ReceiveAsync` with the continuations it runs inline 19.0%; `FlushAsync` 11.3%; `AcceptDatagramAsync` 7.2% inclusive (0.41% self), of which `QuicConnectionCore.AcceptDatagram` is 7.25%, `QuicPacketProtector.Open` 4.6%, `Seal` 4.3%. Self time: kernel `entry_SYSRETQ_unsafe_stack` 9.6%, `ERR_clear_error` 2.4%, `LowLevelLifoSemaphore.Wait` 1.25%, `cfree` 1.1%, `__memset_avx512` 0.95%, `Memmove` 0.72%. No managed frame above 1% is the copy; the copy shows up as allocation and gen0 work, not as a hot frame.
- `dotnet-trace collect --profile cpu-sampling` is rejected in this tool version ("does not apply to `dotnet-trace collect`"), so the trace is `sudo -n dotnet-trace collect-linux --profile cpu-sampling -p <pid> --duration 00:00:05` (system-wide events, 1.7 MB): 36.6% of samples under a system call, `sched_yield` 30.8%, `LowLevelLifoSemaphore.Wait` 32.4% (idle pool threads), `ThreadPoolWorkQueue.Dispatch` 18.5%, `UdpSocketTransport.ReceiveAsync` 16.1% inclusive.

Hypothesis: the listener copies every datagram it receives into a new `byte[received.Count]` (about 1200 bytes, 64 per transfer, 77 KB of the 229 KB) and a datagram that arrives in a `recvmmsg` batch is copied again with `.ToArray()`. The cores take a `ReadOnlySpan<byte>`, so the copy buys nothing, and removing it should cut about 70 KB per transfer and the gen0 collections that go with it.

Change (`ManagedQuicListener`): `AcceptDatagramAsync` takes a `ReadOnlySpan<byte>` and is no longer an `async` method, so the receive path and the batch path both pass a slice of the pooled receive buffer (or of the batch storage) straight to `QuicConnectionSession.Handle`. The two steps that wait (the unknown-version reply and the certificate callback) moved into helpers that never see the span; the version-negotiation reply is built into its own 64-byte array before anything waits. Where the span could be retained past the call, checked one by one: `QuicConnectionCore.HandleDatagram` and `AcceptDatagram` take the span, copy the packet into a pooled buffer to open it (so nothing aliases the receive buffer) and copy what they keep (`_peerSourceId`, the Retry and Initial tokens, held 1-RTT payloads, path-challenge data); `TryDestination` returns either a tracked connection's own ID or a `ToArray()` of the destination ID, so a new connection never points into the buffer; the certificate callback runs after `Handle` returned and gets no datagram; the loop posts its next receive into the buffer only after the synchronous part of the accept returned (every receive is awaited in sequence, and a kept receive is posted after the batch is completed); the queued datagrams are spans over pinned batch storage that is released after the loop, and each is consumed before its accept returns. The injected path (`HandleDatagramAsync`) still copies, because its `ReadOnlyMemory` belongs to the caller until its task completes and it is not the pooled receive buffer. The client loop already decrypted in place from its pooled buffer. Staged packets are not pooled in this stage, and AEAD lifetime, framing, wakes, and the receive thread are untouched.

Result, linuxmini, base tree `5577d4a1a` against the change, built from a clean copy of each, same session:

| Measure | Before | After |
| --- | ---: | ---: |
| `probe quic-loop managed bulk 6`, µs per transfer | 263.2, 268.7, 264.4, 257.7, 256.5 | 267.8, 242.7, 245.1 |
| Allocated per transfer, all threads (probe) | 229,349 to 229,638 B | 160,000 to 160,379 B (-30%) |
| Allocated per transfer (BenchmarkDotNet) | 225,392 B | 158,776 B |
| gen0 collections per 6 s probe run | 648 to 685 | 433 to 475 |
| Counters per transfer | 25.2 datagrams per wake, 12.4 sends, 34.5 pool items | 24.5 datagrams per wake, 12.8 sends, 35.4 pool items |

BenchmarkDotNet, Release, three runs per arm, median of the run medians (block 1 is the measurement the rule is applied to; block 2 repeated it with the new tree first):

| Block | Cell | Before | After | Change |
| --- | --- | ---: | ---: | ---: |
| 1, base first | Bulk 64 KiB | 334.70 µs | 344.19 µs | +2.8% (slower) |
| 1 | Handshake | 1224.14 µs | 1224.18 µs | 0.0% |
| 1 | Small 100-byte | 34.46 µs | 36.11 µs | +4.8% |
| 2, new first | Bulk 64 KiB | 405.76 µs | 350.95 µs | -13.5% |
| 2 | Handshake | 1240.08 µs | 1281.24 µs | +3.3% |
| 2 | Small 100-byte | 34.23 µs | 32.34 µs | -5.5% |
| pooled, 6 runs | Bulk 64 KiB | 358.26 µs | 347.57 µs | -3.0% (2.98%) |
| pooled | Handshake | 1230.97 µs | 1244.40 µs | +1.1% |
| pooled | Small 100-byte | 34.35 µs | 34.24 µs | -0.3% |

Platform medians in block 1 (after tree): bulk 138.04 µs, handshake 1972.68 µs, small 48.25 µs, which gives ratios of bulk 0.401, handshake 1.611, small 1.336. The managed bulk run medians of the base tree alone span 333 to 429 µs, so one block cannot resolve 3%.

Gates on the change: `Titanium.Quic.Tests` (216 tests, the `Slow` category excluded) passed in Release on Windows and on linuxmini, each with the offload on and with `TITANIUM_UDP_OFFLOAD=0`, so the two-peer batch, timer-under-load, starvation, and rebinding tests stayed green; the `Perf` guards (Quic 1 of 1, Tls 3 of 3) and the 41 H3 and MASQUE proxy integration tests passed.

- **Reverted** (its own revert commit). Block 1 has bulk slower by 2.8% and the 100-byte cell slower by 4.8%; block 2 has bulk 13.5% faster but the handshake 3.3% slower; the pooled six-run medians have bulk 2.98% faster (just under the 3% bar) and the handshake 1.1% slower (over the 1% bar). No view clears both bars. The allocation target worked as designed (69 KB less per transfer and a third fewer gen0 collections), but the copy was not the serial cost of the transfer: the time per transfer in the probe moved by at most 5%, inside the spread. Stage 2 (pool the staged-packet buffers) is measured against the tree before this stage.

#### Stage 2: staged-packet buffers and the per-datagram payload copy (reverted)

Profile before the edit, linuxmini, tree `e9d5e8efd` (the tree with stage 1 reverted). Nothing was reinstalled; `sudo -n perf` and `sudo -n dotnet-trace collect-linux --profile cpu-sampling` (plain `dotnet-trace collect` still rejects the profile name) ran against the `probe quic-loop` process; governor `powersave`, `perf_event_paranoid` untouched.

- `probe quic-loop managed bulk 6`, three runs: 233.8, 236.2, 240.5 µs per 64 KiB transfer (platform 117.0 µs). Allocation per transfer on all threads 228,960 to 229,340 bytes, 137.3 KB of it on the caller thread (platform 66.9 KB in total), 723 to 743 gen0 collections in 6 s (platform 412). Counters per transfer: 64.2 listener datagrams in 2.4 to 2.5 wakes (25.3 to 26.7 per wake), 4.4 client wakes, 4.3 ACK-only datagrams, 14.4 to 15.0 reader notifications, 12.4 to 12.5 send calls, 68.6 datagrams sent, 35.2 to 35.5 thread-pool items. `probe alloc` does not cover QUIC; the allocation counter is the probe's all-thread and caller-thread bytes per transfer.
- `sudo -n perf record -F 5000 -g -p <pid>` with `DOTNET_PerfMapEnabled=1` and `DOTNET_EnableWriteXorExecute=0` (3 s, 90,348 samples; with write-xor-execute on, JIT frames land in a memfd mapping and perf cannot name them). By object: kernel 49.5%, `libcoreclr` 27.3% (one address, 18.4% self, with `sched_yield` 25% inclusive: idle pool threads), JIT code 10.1%, `libcrypto` 7.6%. By thread: pool workers 78.9%, the benchmark thread 17.1%, socket threads 3.9%. Inclusive on the managed side: `AcceptDatagram` 7.3%, `StageReady` 5.8%, `SealAndStage` 4.9% (of which `Seal` 4.2%), `Open` 4.6%, `PollTransmit` 1.1%, `QuicLossRecovery.OnAck` 0.7%, `TryStageTransmit` 0.43% (0.16% self). The rent, copy and add of a staged packet is under half a percent of the samples; its cost is the allocation and the gen0 work, not a hot frame.
- `sudo -n dotnet-trace collect-linux --profile cpu-sampling -p <pid> --duration 00:00:03` (1.2 MB trace, written without error).

Hypothesis: the staged buffers are already rented from `ArrayPool`, so what remains per datagram is the sealed packet being rented, sealed, and then copied into a second rented buffer, and a `payload.ToArray()` kept for retransmission (about 1.2 KB, about 69 per transfer, about 70 KB of the 229 KB). Handing the sealed buffer to the staged packet without the copy, and keeping the retransmission copy in a pooled buffer that goes back when the packet is acknowledged, should cut about 67 KB per transfer and the gen0 collections that go with it.

Change (`QuicConnectionCore`, `QuicHandshake`, `QuicLossRecovery`): `SealAndStage` seals into a rented buffer and the staged packet takes ownership of that buffer (`TryStageSealed`), so there is no second rent and copy. For 1-RTT packets the retransmission copy is rented, carries its length (`QuicRetransmit.Length`, `Flight.PayloadLength`), is cleared over its used prefix (it holds plaintext) and returned when the packet is acknowledged, when it is never sent, or when the connection closes. A copy that a lost packet or a probe has handed to the retransmit list is not returned (the garbage collector takes it), and an acknowledged copy that the retransmit list still names is not returned either, because an acknowledgement that clears nothing replays that list. Initial and Handshake copies stay exact arrays (the client keeps its first Initial flight). AEAD lifetime, framing, wakes, the receive thread and the per-datagram copy on the receive side are untouched.

Result, linuxmini, base tree `e9d5e8efd` against the change, each built from a clean copy, same session:

| Measure | Before | After |
| --- | ---: | ---: |
| `probe quic-loop managed bulk 6`, µs per transfer | 233.8, 236.2, 240.5 | 237.3, 227.9, 231.3 |
| Allocated per transfer, all threads (probe) | 228,960 to 229,340 B | 161,832 to 162,413 B (-29%) |
| Allocated per transfer, caller thread (probe) | 137.3 KB | 69.9 KB |
| gen0 collections per 6 s probe run | 723 to 743 | 503 to 522 |
| Counters per transfer | 25.3 to 26.7 datagrams per wake, 12.4 sends, 35.2 pool items | 25.0 to 26.2 datagrams per wake, 12.3 to 12.6 sends, 35.4 to 35.8 pool items |
| Allocated per transfer (BenchmarkDotNet, typical) | about 226 KB | about 159 KB |

BenchmarkDotNet, Release, `--filter "*Quic*"` with the platform listener on, runs alternated between the two trees, median of the run medians per arm. The run medians are far apart (the managed bulk run medians alone span 256 to 469 µs), so the blocks disagree:

| Block (runs per arm) | Bulk 64 KiB | Handshake | Small 100-byte |
| --- | ---: | ---: | ---: |
| A (3, the three-run measurement) | 334.74 to 313.12 µs, -6.5% | 1136.65 to 1092.65 µs, -3.9% | 38.15 to 33.65 µs, -11.8% |
| B (3, change first) | 341.17 to 326.80 µs, -4.2% | 1205.40 to 1208.40 µs, +0.3% | 33.66 to 32.92 µs, -2.2% |
| C (6) | 360.13 to 335.51 µs, -6.8% | 1171.61 to 1205.59 µs, +2.9% | 37.03 to 32.50 µs, -12.2% |
| D (24) | 339.29 to 367.27 µs, +8.3% | 1194.67 to 1170.78 µs, -2.0% | 33.61 to 32.84 µs, -2.3% |
| all four (36) | 340.39 to 347.75 µs, +2.2% | 1182.49 to 1172.34 µs, -0.9% | 34.34 to 32.89 µs, -4.2% |

Platform medians over the 36 runs (change tree): bulk 145.27 µs, handshake 1808.48 µs, small 40.85 µs, which gives ratios (platform over managed) of bulk 0.418, handshake 1.543, small 1.242. The base tree reads bulk 0.417 (141.85 over 340.39), handshake 1.505, small 1.226.

Gates on the change: `Titanium.Quic.Tests` (216 tests, the `Slow` category excluded) passed in Release on Windows with the offload on and with `TITANIUM_UDP_OFFLOAD=0`, so the two-peer batch, timer-under-load, starvation, and rebinding tests stayed green; the `Perf` guards (Quic 1 of 1, Tls 3 of 3) passed, and the H3 and MASQUE proxy integration tests passed (44 passed, 189 skipped on Windows, none failed).

- **Reverted** (its own revert commit). The allocation target worked (67 KB less per transfer, 29%, and about 30% fewer gen0 collections), and the three-run block A and blocks B and C each cleared the 3% bulk bar, but block D read bulk 8.3% slower, and over all 36 runs bulk is 2.2% slower, so no gain of 3% is shown. The probe, which runs 25,000 transfers per run and is steadier, moved from 236.8 to 232.1 µs (-1.9%). As in stage 1, the allocation is not the serial cost of the transfer; the time per transfer sits in the kernel, the pool wake-ups and the cipher, not in the copies. Stage 3 (AEAD per packet) is measured against the tree before this stage.

#### Phase C candidate 1: allocation (receive copy and staged-packet copy re-applied, then the per-datagram allocations)

Each commit was screened by the Tier 1 rule on linuxmini (governor `powersave`, unchanged): `probe quic-loop managed bulk 5`, the two arms alternated, 5 runs of 5 seconds, each arm built from a clean copy of its commit, bulk time compared by median and all-thread bytes per transfer by mean. The 100-byte and handshake probes ran once per kept commit (`probe quic-loop managed small 5` and a new `probe quic-handshake managed 5`, which repeats the benchmark's QUIC handshake after a warm-up of 50). Gates on every product commit: `Titanium.Quic.Tests` in Release (217 tests, `TestCategory!=Slow&TestCategory!=Perf`) with the offload on and with `TITANIUM_UDP_OFFLOAD=0`, on Windows and on linuxmini.

| Commit | Change | Bulk median, parent to commit | All-thread bytes per transfer | Verdict |
| --- | --- | ---: | ---: | --- |
| `dd877ed8d` | decrypt in the pooled receive buffer (new commit, ports `7d20c61d7`) | 246.5 to 240.9 µs (-2.3%) | 231,200 to 162,000 | kept |
| `4b8b18d46` | stage the sealed packet without a copy, pool the retransmission payload (new commit, ports `958ce839e`) | 242.8 to 243.9 µs (+0.5%) | 162,100 to 94,600 | kept |
| `2f4f4bc54` | reuse the endpoint of a recent source (single read and the Linux batch read) | 236.9 to 238.8 µs (+0.8%) | 94,600 to 89,700 | kept |
| `af1ea9f39` | build a path from stack addresses (no `GetAddressBytes`) | 230.8 to 238.0 µs (+3.1%) | 89,288 to 89,531 (did not fall) | reverted |
| `3e46e1186` | key the listener's connection table by ID bytes with a span lookup (no `Convert.ToHexString`) | 235.0 to 242.9 µs (+3.4%); a second block read 238.6 to 238.0 µs (-0.3%); the ten runs together +2.0% | 89,504 to 86,210 | reverted |
| `fea14e24c` | copy the stream list into a kept array in `NotifyStreams` | 239.4 to 237.5 µs (-0.8%) | 89,679 to 89,086 | kept |
| `72a0a53b9` | one destination `SocketAddress` reused under the send lock | 238.0 to 240.4 µs (+0.8%) | 89,161 to 88,990 | kept |

Why the two reverts. `af1ea9f39`: the bytes per transfer did not fall, so the allocation it targeted does not show in the count (each call to `GetAddressBytes` is two short arrays), and bulk read 3.1% slower; the revert is a new commit. `3e46e1186`: the bytes fell by about 3,300 per transfer, but the first block read bulk 3.4% slower, and the second block of five, run to see whether the first was this cell's two-speed spread, read -0.3%. The ten runs together read +2.0%, over the 1% bar, so the commit was reverted rather than kept on the better block. The idea is sound and can be retried with a cheaper hash or a cached key per connection if a later change needs the 3 KB.

Handshake and 100-byte probes, once per kept commit (the baseline is `20495a3d8`: small 27.7 µs, handshake 1057.7 µs, 123,000 to 124,000 bytes per handshake). A move above 1% does not revert an allocation commit under this rule; it is recorded here.

| Commit | Small 100-byte (µs, two runs where taken) | Handshake (µs, two runs where taken) |
| --- | ---: | ---: |
| `dd877ed8d` | 27.2 (-1.8%) | 1085.7 (+2.6%) |
| `4b8b18d46` | 28.3, 26.9 | 1051.3, 1054.6 (-0.6% to -0.3%) |
| `2f4f4bc54` | 27.3, 27.8 | 1042.5, 1058.6 (-1.4% to +0.1%) |
| `fea14e24c` | 27.2, 27.7 | 1073.6, 1077.2 (+1.5% to +1.8%) |
| `72a0a53b9` | 26.5, 27.2 | 1062.7, 1087.3 (+0.5% to +2.8%) |

The handshake moves are inside the 1,040 to 1,090 µs spread that identical code shows between runs, and the 100-byte cell stays between 26.5 and 28.3 µs. The first two rows are the receive-copy and staged-copy changes that were reverted earlier for a 3% time bar; under the allocation rule they are kept because bytes per transfer fell and bulk did not regress.

Allocation parity on linuxmini at `72a0a53b9`, `probe quic-loop bulk 5`, five runs each, all-thread bytes per 64 KiB transfer (the platform arm uses `TITANIUM_QUIC_PLATFORM_LISTENER=1`):

- Managed: 88,530; 88,651; 88,729; 88,765; 89,174 (median 88,729).
- Platform: 66,814; 67,548; 67,613; 67,699; 67,746 (median 67,613).

Managed is still about 21,100 bytes per transfer (31%) above the platform, down from about 231,200 at `20495a3d8` (the platform was 66 to 67 KB then as well). The guard `QuicParityGuardTests.Bulk_AllocatesNoMoreThanThePlatformStack` is **deferred**: it would be red on this machine, and the threshold is the measured platform number, not a constant, so it lands in the commit that brings managed to or below the platform. The per-transfer bulk time at `72a0a53b9` is about 238 µs managed against 118 to 141 µs platform, unchanged by this candidate (the bulk bar is 0.98 and this candidate was never expected to reach it).

The bytes left are not attributed to a call site yet: the per-datagram objects named in the plan are gone or measured as free, so the next step is an allocation profile of the managed bulk loop rather than another guess. The reusable reader wait (candidate 5 in the plan, a new `TaskCompletionSource` per notify) is the named allocation that this candidate does not touch.

#### Phase C candidate 2: Linux wire (UDP_GRO, a 1476-byte path, GSO in chunks) (kept)

Commit `67b15aad9`, screened against its parent `027400730` by the Tier 1 rule on linuxmini (governor `powersave`, unchanged): `probe quic-loop managed bulk 5`, `probe quic-loop managed small 5`, and `probe quic-handshake managed 5`, the two arms alternated, 5 runs of 5 seconds, each arm built from a clean copy of its commit. No Tier 2 run: the orchestrator schedules it after this candidate.

What changed, all off when `TITANIUM_UDP_OFFLOAD=0`, and none of it on Windows or macOS:

- **GRO.** `UDP_GRO` is turned on with `Socket.SetRawSocketOption` (base library). The one native call is the `recvmmsg` that already lived in `Titanium.Quic.UdpOffload`, which now also gives each message a control-message area, reads the `UDP_GRO` segment size from it (the kernel writes it as 4 bytes, and 2 are accepted too), and cuts a coalesced message into its datagrams. A startup loopback probe checks that a read hands back exactly the datagrams that were sent, both plain and from a segmented send, before the option is ever set on a socket.
- **When GRO starts.** A socket that has `UDP_GRO` on cannot be read with a plain receive, because the receive returns a whole run as one datagram without the size of its pieces. The coalescing read waits with a one-byte `MSG_PEEK` receive (the datagram stays queued) and takes its datagrams with `recvmmsg`, which is one more system call than a plain read. A first version turned it on for every connection and cost the short cells: the 100-byte probe read 27.1 to 30.3 µs (+12%) and the handshake 1065.0 to 1149.4 µs (+8%, and 120 KB to 730 KB per handshake because a read that was cut short kept its 2 MiB batch). It now starts only after 16 datagrams of 1000 bytes or more in a row, so a handshake (at most a few full-size datagrams) and a short exchange never start it; only the listener and the client connection enable it (their loops are the one reader of the socket), and a transport used by overlapping readers keeps the plain read. A batch that a closed transport still holds goes back to the pool.
- **GSO kept, in chunks.** A segmented send is limited to 64 pieces and 65,507 bytes. At 1476 bytes a full flush of 64 datagrams is 94,464 bytes, which the kernel refuses, and the old code then fell back to `sendmmsg`. The flight now goes out as several segmented sends, and a refusal part way reports how many datagrams went so the caller sends the rest one at a time.
- **Path MTU.** A live connection runs the existing search (`SendPathMtuProbe`) once its handshake is complete and it has moved 32 KiB, one probe at a time on the acknowledgements that come back, with the maximum set to 1476 (`ReportTunnelMaximum`). Both ends search, the listener's sessions through the listener's transport. The search never goes toward 65,527 or the loopback MTU. A transport names its own limit (`PathProbeLimit`), and only the Linux UDP transport with the offload on names one, so every other transport stays at 1200. The bisection now rounds up, because it stopped at 1475 and never tried the cap itself; the existing `QuicPathMtuTests` and simulator MTU tests pass unchanged. A lost probe above the ceiling lowers the limit and a lost confirmation probe returns the ceiling to 1200, as before.

Tier 1, linuxmini, `probe quic-loop managed bulk 5`, µs per 64 KiB transfer, five alternated runs:

| Arm | Runs | Median |
| --- | --- | ---: |
| Parent `027400730` | 234.3, 238.9, 240.3, 235.1, 235.9 | **235.9** |
| `67b15aad9` | 181.1, 178.3, 175.4, 178.5, 188.7 | **178.5** |

Bulk **-24.3%** (the first version, which also had GRO on from the first read, read 238.2 to 182.3, -23.5%). All-thread bytes per transfer fall too, 88,735 to 85,948 (mean). The 3% bar is cleared by a wide margin.

The short cells, same method:

| Cell | Parent median | `67b15aad9` median | Change |
| --- | ---: | ---: | ---: |
| 100-byte exchange, 5 runs | 27.4 µs | 27.5 µs | +0.4% |
| Handshake, 5 runs, parent first | 1037.0 µs | 1065.4 µs | +2.7% |
| Handshake, 5 runs, candidate first | 1062.8 µs | 1070.4 µs | +0.7% |
| Handshake, the parent binary against itself (noise floor), second arm | 1063.9 µs | 1070.1 µs | +0.6% |
| Handshake, 10 runs, order flipped each run | 1064.7 µs | 1065.3 µs | +0.1% |
| Handshake, all 20 pairs pooled | 1059.0 µs | 1066.3 µs | +0.7% |

The first handshake block alone is over the 1% line. The same binary run against itself read the second slot 0.6% slower, the flipped-order block read +0.7%, and ten runs with the order flipped each time read +0.1%, so the first block's +2.7% is run-to-run spread, the same spread the playbook records for identical code (1,040 to 1,090 µs), and the pooled difference is under the bar. Handshake bytes are 119,000 to 124,000 on both arms. The 100-byte cell is within 1%. The rule is met, and the commit is kept.

**Datagrams per 64 KiB transfer** (`probe quic-loop managed bulk`, the path counters, parent to `67b15aad9`): client-to-server datagrams 64.2 to 48.1, all datagrams sent 69.1 to 52.9, listener wakes 2.7 to 2.2, send calls 12.9 to 12.8. The platform arm sends 47.98 data datagrams of 1472 bytes. **Ceiling reached: 1476 bytes** on both ends of the connection. `strace` of a 2 s bulk run shows `UDP_SEGMENT` set to 1476 on 27,978 of the 28,010 segmented sends, and the receiver's `recvmmsg` returns a `UDP_GRO` control message of 1476 on 27,977 messages (the rest are a handful of sends at the sizes the search passed through, 1475, 1459, and 1407). Segment size 1476 against the platform's 1472 is the only size difference left on the wire; the cap was set by the plan from the platform's largest datagram.

Gates: `Titanium.Quic.Tests` in Release with `TestCategory!=Slow&TestCategory!=Perf`, 221 of 221 on Windows and on linuxmini, with the offload on and with `TITANIUM_UDP_OFFLOAD=0`. That includes `QuicPathMtuTests`, the black-hole tests, the simulator MTU tests, and the new `QuicLinuxWireTests` (a coalesced read hands back every datagram of three runs in order with the source address, a coalescing read waits and cancels, the coalescing read starts on bulk traffic and not on a short exchange, and a live connection reaches 1476 on both ends with the offload on and stays at 1200 with it off or off Linux). No soak, no 10k sample, no Tier 2.

#### Tier 2 after Linux wire

The Tier 2 verdict for Phase C candidate 2, tree `51e522fea` (the candidate is `67b15aad9`, this record is the docs commit on top). **This is an intermediate verdict, not the finish:** candidates 3 through 8 of Phase C are still open, and the bulk cell does not pass.

Method, unchanged from the two-tier rule above. linuxmini, governor `powersave` (confirmed before and after the runs, never changed), .NET 10.0.15 on 12 processors, kernel `7.0.0-44-generic`. Three separate process launches of the official cells, Release, `--filter "*Quic*"`, built with `$HOME/.dotnet/dotnet build benchmarks/Titanium.Managed.Benchmarks -c Release`. The launches are `$HOME/.dotnet/dotnet run --project benchmarks/Titanium.Managed.Benchmarks -c Release --no-build -- --filter "*Quic*"`, with `TITANIUM_QUIC_PLATFORM_LISTENER=1` exported for the platform arm. `$HOME/.dotnet` has to be on `PATH` as well as in `DOTNET_ROOT`, or the child process BenchmarkDotNet builds is skipped with "BenchmarkDotNet requires dotnet SDK to be installed". `TlsBenchmarkConfig` is unchanged (1 warm-up, 10 iterations, `InvocationCount=1`, `UnrollFactor=1`, `LaunchCount=1`), `QuicBenchmarks.cs` is unchanged, `WarmupCount` is unchanged, no `OperationsPerInvoke` was added, `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` and `TITANIUM_SOAK_SECONDS` were not set, and every socket is a loopback ephemeral port.

**Run medians, µs, as BenchmarkDotNet reported them** (the `Median` column of each run's summary):

| Launch | Bulk managed | Bulk platform | Handshake managed | Handshake platform | 100-byte managed | 100-byte platform |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 291.0 | 160.9 | 1150 | 1781 | 31.62 | 42.99 |
| 2 | 322.9 | 138.4 | 1245 | 1758 | 39.82 | 38.68 |
| 3 | 360.7 | 136.7 | 1319 | 1878 | 30.25 | 39.06 |
| **median of the three** | **322.9** | **138.4** | **1245** | **1781** | **31.62** | **39.06** |

**Ratios at the median of the run medians**, latency cells platform over managed and bulk managed over platform, per the README parity definition:

| Cell | Managed (µs) | Platform (µs) | Ratio | Bar | Verdict |
| --- | ---: | ---: | ---: | --- | --- |
| Handshake | 1245 | 1781 | **1.431** | at least 1.00 | pass |
| 100-byte | 31.62 | 39.06 | **1.235** | at least 1.00 | pass |
| Bulk 64 KiB | 322.9 | 138.4 | **0.429** | at least 0.98 | **fail** |

The bulk ratio per launch, managed over platform, is 0.553, 0.429, and 0.379. It is below 0.98 in every launch and well clear of the 0.98 to 1.00 noise band, so the overlapping-interval allowance does not apply: in launch 1 the managed 99.9% interval is 193.8 to 407.0 µs and the platform interval is 143.2 to 186.8 µs, which do not overlap. Allocated per 64 KiB transfer (MemoryDiagnoser, managed bytes on the benchmark thread) is 82.62 KB, 87.80 KB and 82.01 KB managed against 67.41 KB, 68.02 KB and 66.62 KB platform, so **allocation parity still does not hold** either; the guard stays deferred.

Read against the earlier official run at `92611a08d` (bulk 315.8 managed against 141.3 platform, 0.447), the bulk cell did not improve: 322.9 against 138.4 µs, 0.429. That is worth stating plainly, because the Tier 1 warm probe recorded the same candidate as bulk 235.9 to 178.5 µs (-24.3%). The warm probe sees the candidate and the official cell does not. The two are different instruments on this path, not the same measurement twice: the probe runs 25,000 back-to-back transfers with no idle gap, while the official cell is 1 warm-up and 10 single invocations separated by BenchmarkDotNet's own gaps at a `powersave` clock, which Phase B2 already measured as costing +42% over the warm probe and as landing mostly on the first listener wake, the send syscall, the batch read and the ACK round trip. Neither the platform medians nor the managed medians are from the same session as `92611a08d`, so the cross-session comparison is indicative and not a controlled A/B; the within-session ratio above is the number that counts.

No product code changed for this record. No `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, or `WarmupCount` change, no `OperationsPerInvoke`, no soak variable, no CI dispatch, no Inspector default flip, and candidate 3 (Windows USO) was not started.

#### Phase C candidate 3: Windows wire (UDP_SEND_MSG_SIZE and a synchronous send) (kept)

Screened on this Windows PC (build 26300) by the Tier 1 rule: `probe quic-loop managed bulk 5`, `probe quic-loop managed small 5`, `probe quic-handshake managed 5`, 5 runs of 5 seconds, the parent arm (`TITANIUM_UDP_OFFLOAD=0`, which is the parent's behaviour on Windows) and the candidate alternated in the same process image, with the platform arm (`TITANIUM_QUIC_PLATFORM_LISTENER=1`, run from the apphost that has the firewall rule) between them. No Tier 2 run.

What changed, Windows and IPv4 only, off with `TITANIUM_UDP_OFFLOAD=0`, and nothing on Linux or macOS:

- **UDP_SEND_MSG_SIZE.** Set with `Socket.SetRawSocketOption` (level 17, option 2), so there is no native import. A startup loopback probe sends 19 bytes with a piece size of 8 and requires 8, 8, and 3 on the other side, and then requires a whole datagram after the size is set back to zero. A run of equal-sized datagrams from the drain buffer (they sit back to back), with at most one shorter one at the end, goes out as one `SendTo` of the joined bytes, up to 65,507 bytes. Runs that are not adjacent in memory are copied into one scratch block. The size is set only when it changes, and a datagram longer than the size on the socket clears it first, so a path-MTU probe is never cut. A refused cut send turns the cutting off for that socket and the datagrams go one at a time.
- **Synchronous send.** The socket is non-blocking, `SendTo` is called on the caller, and `SendToAsync` is the fallback on `WouldBlock`. Receives are overlapped and are not affected. `_send` is taken with a zero wait first, so an idle socket never builds an await.
- **Receive coalescing was not added.** The platform listener's use of `UDP_COALESCED_INFO` could not be observed on this PC (no socket-option trace is available without a driver or an ETW session that needs elevation), and the managed timeline does not show receive dominating: the listener takes about 30 datagrams per wake on bulk.

Bulk, µs per 64 KiB transfer, alternated, 5 runs:

| Arm | Runs | Median |
| --- | --- | ---: |
| Parent (offload off) | 787.9, 790.3, 784.6, 777.2, 798.4 | **787.9** |
| Candidate | 696.1, 671.4, 683.3, 708.6, 680.1 | **683.3** |
| Platform | 366.6, 351.6, 366.9, 350.6, 350.7 | 351.6 |

Bulk **-13.3%**. Send calls per transfer fall from 101 to about 40, and all-thread bytes from about 138,800 to 124,500. The Windows bulk ratio is still about 0.51 against the platform's 351.6 µs, so the Windows cell does not pass yet.

| Cell | Parent median | Candidate median | Change |
| --- | ---: | ---: | ---: |
| 100-byte, 5 runs | 55.8 µs | 54.6 µs | -2.2% |
| Handshake, 5 runs | 2812.2 µs | 2872.5 µs | +2.1% |
| Handshake, 8 more runs, three arms rotated | 2844.5 µs | 2861.2 µs | +0.6% |
| Handshake, 12 more runs, order flipped each run | 2844.4 µs | 2845.4 µs | +0.03% (means 2849.6 and 2875.9, +0.9%) |

The first handshake block alone is over the 1% line. Longer blocks put the medians within 0.6%, and a variant that sends single datagrams with `SendToAsync` read the same as the candidate (2851.5 µs), so the single-datagram synchronous send is not the cause. The parent alone spans 2800 to 3151 µs between runs. The rule is read as met, and the commit is kept.

linuxmini check (governor `powersave`, unchanged), the parent `87864a911` built from a clean archive against `1613408b2`, 5 alternated runs of 5 seconds, median: bulk 183.5 to 174.4 µs (-5.0%, run to run noise on the same code), 100-byte 27.4 to 26.8 µs (-2.2%), handshake 1074.9 to 1056.1 µs (-1.7%). Nothing regressed, as expected: the change is Windows only. The commit is `1613408b2`.

Gates: `Titanium.Quic.Tests` Release, `TestCategory!=Slow&TestCategory!=Perf`, 224 of 224 with the offload on and 224 of 224 with `TITANIUM_UDP_OFFLOAD=0`. The new `QuicWindowsWireTests` check that runs, mixed sizes, adjacent and non-adjacent slices, and a long lone datagram after a cut size arrive whole and in order.

### Tier 2 after Windows wire

The Tier 2 verdict for Phase C candidate 3, tree `2f1d4f98b` (the candidate is `1613408b2`, this record is the docs commit on top). **This is an intermediate verdict, not the finish:** candidates 4 through 8 of Phase C are still open, and the bulk cell does not pass.

Method, unchanged from the two-tier rule above. The Windows PC that ran the Tier 1 screen for this candidate: AMD Ryzen 5 7640HS, 6 cores and 12 logical processors, Windows 11 build `26300.10075`, .NET 10.0.15 on SDK 10.0.404, `X64 RyuJIT AVX-512F+CD+BW+DQ+VL+VBMI`, workstation concurrent GC. Three separate process launches of the official cells, Release, `--filter "*Quic*"`, from `benchmarks\Titanium.Managed.Benchmarks\bin\Release\net10.0\Titanium.Managed.Benchmarks.exe` (the apphost that carries the `Titanium.QuicPlatformListen.BenchmarkApphost` allow rule, so `dotnet run` and its proxy process are not on the listen path). `TITANIUM_QUIC_PLATFORM_LISTENER=1` was set for the platform arm in every launch. `TlsBenchmarkConfig` is unchanged (1 warm-up, 10 iterations, `InvocationCount=1`, `UnrollFactor=1`, `LaunchCount=1`), `QuicBenchmarks.cs` is unchanged, `WarmupCount` is unchanged, no `OperationsPerInvoke` was added, `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` and `TITANIUM_SOAK_SECONDS` were not set, and every socket is a loopback ephemeral port. No firewall prompt appeared; both allow rules were confirmed present and enabled before the first launch.

**Run medians, µs, as BenchmarkDotNet reported them** (the `Median` column of each run's summary; the handshake cell is 5 handshakes per invocation and the 100-byte cell is 50 exchanges per invocation, as the cells are defined):

| Launch | Bulk managed | Bulk platform | Handshake managed | Handshake platform | 100-byte managed | 100-byte platform |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 861.0 | 384.1 | 2503 | 4730 | 72.72 | 89.11 |
| 2 | 870.0 | 351.3 | 2538 | 4829 | 76.55 | 87.04 |
| 3 | 816.8 | 343.4 | 2579 | 4767 | 76.25 | 77.75 |
| **median of the three** | **861.0** | **351.3** | **2538** | **4767** | **76.25** | **87.04** |

**Ratios at the median of the run medians**, latency cells platform over managed and bulk managed over platform, per the README parity definition:

| Cell | Managed (µs) | Platform (µs) | Ratio | Bar | Verdict |
| --- | ---: | ---: | ---: | --- | --- |
| Handshake | 2538 | 4767 | **1.878** | at least 1.00 | pass |
| 100-byte | 76.25 | 87.04 | **1.142** | at least 1.00 | pass |
| Bulk 64 KiB | 861.0 | 351.3 | **0.408** | at least 0.98 | **fail** |

The bulk ratio per launch, managed over platform, is 0.446, 0.404, and 0.420. It is below 0.98 in every launch and well clear of the 0.98 to 1.00 noise band, so the overlapping-interval allowance does not apply: in launch 1 the managed 99.9% interval is 753.8 to 942.2 µs and the platform interval is 349.0 to 420.7 µs, in launch 2 they are 751.8 to 987.8 against 313.5 to 428.7 µs, and in launch 3 738.1 to 908.8 against 306.5 to 396.1 µs, which do not overlap in any launch. The platform bulk median is stable across the three launches (384.1, 351.3, 343.4 µs); the managed bulk median spans 816.8 to 870.0 µs. Allocated per 64 KiB transfer (MemoryDiagnoser, managed bytes on the benchmark thread) is 118.74 KB, 199.82 KB and 118.15 KB managed against 67.46 KB, 67.67 KB and 67.18 KB platform, so **allocation parity still does not hold** either and the guard stays deferred.

Read against the earlier Windows official run at `92611a08d` (bulk 863 µs managed against 349 µs platform, 0.41), the bulk cell did not move: 861.0 against 351.3 µs, 0.408. That matches the Tier 1 probe, which recorded this candidate as bulk 787.9 to 683.3 µs (-13.3%) with the platform arm at 351.6 µs and called the resulting ratio about 0.51; the official cell lands at 0.408 rather than 0.51 because its managed median sits above the warm probe's 683.3 µs, the same probe-to-cell gap Phase B2 measured on linuxmini, while the platform cell reads almost exactly the probe's number (351.3 against 351.6 µs). The Windows handshake and 100-byte cells pass with room, as they did at `92611a08d` (1.91 and 1.30), and the handshake ratio has drifted slightly down with the managed median moving 2.503 to 2.579 ms.

No product code changed for this record. No `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, or `WarmupCount` change, no `OperationsPerInvoke`, no soak variable, no CI dispatch, no Inspector default flip, and candidate 4 was not started. linuxmini was not re-measured; its Tier 2 bulk ratio stays 0.429 as recorded above.

#### Phase C candidate 4: the per-datagram receive core (one commit kept, two attempts reverted)

Parent `863efb239`. Tier 1 on linuxmini (governor `powersave`, unchanged, `perf_event_paranoid` untouched): `probe quic-loop managed bulk 5`, `probe quic-loop managed small 5` and `probe quic-handshake managed 5`, the parent and the candidate alternated, 5 runs of 5 seconds, each arm built from a clean archive of its commit. No Tier 2 run, no official BenchmarkDotNet run, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs` or `WarmupCount` change.

**The sample.** `sudo -n perf record -F 5000 -g` attached to the warm managed bulk probe (`DOTNET_PerfMapEnabled=1`, `DOTNET_EnableWriteXorExecute=0`; the probe ran 16 s and perf attached after 8 s for 6 s, so tier-0 code and the start-up are out of it), tree `863efb239`, 186,516 samples, 168.2 µs per transfer. Samples whose stack holds `sched_yield` or `LowLevelLifoSemaphore.Wait` are removed (33.3%), which leaves 124,402 active samples. Leaf shares of the active samples: `libcoreclr` 35.4% (native pool spinning with no managed frame above it, so it stays in the denominator), kernel 33.2%, managed JIT code 14.2%, `libcrypto` 9.6%, `libc` 3.3%. All shares below are of active samples. One percent is about 7 µs of CPU per transfer (35.7k transfers in the window).

The receiver's per-datagram path is `ManagedQuicListener.AcceptDatagramAsync` with everything it calls: 9.23% of active, about 64 µs of CPU per transfer, 1.3 µs for each of the 48 datagrams. Inside it:

| Share of active | Method | Note |
| ---: | --- | --- |
| 4.79% | `AesGcm.DecryptCore` (OpenSSL) | not touched: a crypto rewrite is out of scope |
| 1.21% | `ManagedQuicListener.AcceptDatagramAsync` self | lock, scan of the connection table, `Convert.ToHexString`, `PathOf`, `GetUtcNow` |
| 0.65% | `ArrayPool.Rent` 0.31 and `Return` 0.34 | two pooled arrays for each packet in `QuicConnectionCore.AcceptDatagram` |
| 0.23% | `Span.Clear` and `ZeroMemory` | zeroing 1.4 KB of plaintext after each packet |
| 0.22% | `Memmove` | the copy of the whole packet into the rented array, and the ring fill |
| 0.26% | `QuicConnectionCore.AcceptDatagram` self | |
| 0.48% | `QuicFrameReader.TryNext` inclusive | self 0.26, `Take` 0.10, `ReadStream` 0.18 inclusive, `QuicVarInt.TryDecode` 0.08 |
| 0.41% | `QuicFlow.AcceptStream` inclusive | `QuicReassembly.Push` 0.29, `QuicReceiveRing.Write` 0.24 |
| 0.23% | `QuicPacketProtector.Open` self | |
| 0.11% | `QuicHeaderProtection.Apply` inclusive | `Mask` 0.05 |
| 0.34% | ACK range bookkeeping | `AcknowledgeEliciting` 0.08, `AddReceived` 0.11 (inclusive), `MarkAddressValidated` 0.07, `ArmIdle` 0.06, `QuicConnectionCore.IndexOf` 0.05 under the root; `QuicAckTracker` does not show |

So the managed core that is not OpenSSL is about 4.2% of active CPU, about 30 µs per transfer or 0.6 µs a datagram, and half of it is the listener's routing and the two pooled arrays. Nothing else in the named core is above 0.5%. libcrypto as a whole is 9.6% of active here (`AesGcm.EncryptCore` 5.5% and `DecryptCore` 5.3% inclusive on the two ends), which is why managed AES-GCM stays out.

**Kept: `7236e595d`, open a received packet from the datagram with a header-only copy and a core-owned plaintext buffer.** `QuicConnectionCore.AcceptDatagram` rented two arrays per packet, copied the whole packet into one so that header protection could be removed in place, and zeroed and returned the plaintext one. `QuicPacketProtector.OpenFrom` copies only the bytes up to the packet-number field (a stack buffer, a heap array only past 128 bytes, which is a long header with a big token), removes header protection on that copy, and decrypts straight from the caller's datagram into a plaintext buffer the core owns and grows when a longer packet comes. The datagram is never changed. The plaintext buffer is wiped when the core is disposed and no longer after every packet (nothing else can reach it, and the same bytes sit in the receive ring until they are read). That moves 2 KiB onto each core, which is why bytes per handshake rise by about 5 KB. A new test, `OpenFromReadsThePacketInPlaceAndMatchesOpen`, covers the equality with `Open`, the untouched input, the rejections, and a header past the stack copy.

| Tier 1 on linuxmini | Parent `863efb239` | `7236e595d` | Change |
| --- | ---: | ---: | ---: |
| Bulk, 5 runs, median | 177.5 µs (180.1, 180.9, 175.8, 168.3, 177.5) | **169.5 µs** (164.3, 179.7, 164.5, 169.5, 171.4) | **-4.5%** |
| Bulk, 5 more runs, order flipped each run | 183.7 µs | 173.3 µs | -5.7% |
| 100-byte exchange, 5 runs | 27.2 µs | 27.0 µs | -0.7% |
| Handshake, 5 runs | 1062.6 µs | 1053.4 µs | -0.9% |
| All-thread bytes per bulk transfer | 85,929 | 86,192 | within the run spread (85,782 to 86,551) |
| All-thread bytes per handshake | 121,522 | 126,366 | +4.0% |

The head of the branch has the same source as `7236e595d` (the two later attempts are reverted), and `Titanium.Quic.Tests` Release with `TestCategory!=Slow&TestCategory!=Perf` passes 225 of 225 on Windows and on linuxmini, with the offload on and with `TITANIUM_UDP_OFFLOAD=0`. After the change the subtree is 8.42% of active (a second sample, same method): the rent and return are gone and `OpenFrom` self is 0.30%.

**Windows, once, on this PC (build 26300), managed arm only** (the platform arm was not run, so `TITANIUM_QUIC_PLATFORM_LISTENER` stayed unset and no firewall prompt could appear; the UDP allow rules were not touched), parent against `7236e595d` in alternation, 5 runs of 5 seconds: bulk 678.1 to 682.7 µs (+0.7%, run spread 663 to 703), 100-byte 53.8 to 49.2 µs (-8.6%), handshake 2842.6 to 2806.9 µs (-1.3%). Bulk is under the 1% line, so the commit stays.

**Reverted: `2ad3a3348`, route a short-header datagram to the last connection and build its path once** (reverted by `329f994f8`). A one-entry hint skipped the table scan, the hex key and the lock, and a per-connection memo skipped `PathOf`. Bulk read 178.2 to 172.8 µs (-3.0%) in the first block of five and 172.9 to 178.6 µs (+3.3%) in a flipped second block; the ten runs together read 174.3 to 176.1 µs (+1.0%). Bytes per transfer fell 86,420 to 83,992. The two blocks disagree in sign, so the gain is not there and the commit was reverted rather than kept on the first block. This is the third time a routing cut has not shown (`3e46e1186` and `af1ea9f39` before it): the routing self time is 1.2% of active, about 8 µs of CPU, and the probe's run-to-run spread is 3%.

**Reverted: `c67fde79f` and `295787f5b`, decode a frame in place and update the path counters through a span** (reverted together by `bcc2a2a6c`). `c67fde79f` does not build: `QuicFrameReader.TryNext` writes spans into its `out` frame, and ref safety refuses `ref frame` on an `out` parameter, which is why the code decodes into a local and copies. `295787f5b` restored that copy and kept only the span access in `AddReceived`, `MarkAddressValidated` and `IndexOf`. Against `329f994f8`, bulk read 178.3 to 177.1 µs (-0.7%), under the 3% bar. The named frame-parse and bookkeeping methods are each at or under 0.5% of active, so there is nothing larger left in them to cut without touching the wire or the crypto.

**Cold `probe quic-trace 2000 3000 - 2`** (the 2 ms idle before each transfer, built with `-p:QuicTrace=true`, three runs of each tree alternated; every figure includes the trace's own 15 to 25 µs). Transfer wall, mean and median: before (`863efb239`) 354.7 and 318.4, 369.8 and 325.1, 381.3 and 343.2 µs; after (head, `7236e595d` source) 369.6 and 332.4, 356.6 and 321.3, 365.9 and 333.7 µs. The means are 368.6 and 364.0 µs and the medians 325.1 and 332.4 µs, so the cold transfer did not move. Receiver listener passes: 226.5, 239.5 and 247.4 before, 233.1, 222.4 and 231.4 µs after (-3.7% on the mean of the three). The receiver's managed core is a small part of a cold transfer, where the first listener wake (about 67 µs against 15 warm), the send syscalls and the ACK round trip dominate, as Phase B2 found.

**Verdict.** One commit is kept: the warm bulk probe fell about 4.5 to 5.7% and the short cells did not regress on either machine. It does not change the official cell's cold start and no claim is made for the official bulk ratio (0.429 on linuxmini, 0.408 on Windows at the last Tier 2). The rest of the named receive core is too small to see with this probe. Candidates 5 (reusable waits and the wake-before-ACK order), 6 (send copy), 7 (listener thread) and 8 (managed AES-GCM) are untouched.

#### Phase C candidate 5: reader wake order, reusable waits, and the receive timer (all three reverted)

Parent `9ca14f386`. Three commits, each screened by the Tier 1 rule on linuxmini (governor `powersave`, unchanged): `probe quic-loop managed bulk 5`, `probe quic-loop managed small 5` and `probe quic-handshake managed 5`, the parent and the candidate alternated, 5 runs of 5 seconds, each arm built from a clean archive of its commit. The parent of the second and third commits is the revert of the one before it, which has the same source as `9ca14f386`, so the `9ca14f386` build served as the parent arm for all three. No Tier 2 run, no official BenchmarkDotNet run, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs` or `WarmupCount` change, no send-copy change, no listener thread, no `AesGcm` change. Gates on the two commits that reached the Windows check: `Titanium.Quic.Tests` Release with `TestCategory!=Slow&TestCategory!=Perf`, with the offload on and with `TITANIUM_UDP_OFFLOAD=0`, passed (226 of 226 for the second commit with its new test, 229 of 229 for the third).

| Tier 1 on linuxmini, median of 5 | Bulk (µs) | 100-byte (µs) | Handshake (µs) | Bytes per bulk transfer | Verdict |
| --- | --- | --- | --- | --- | --- |
| `d22d02009` wake the readers before the ACK flush, parent 175.7 / 26.6 / 1044.8 | **174.1 (-0.9%)** | 26.8 (+0.8%) | 1067.3 (+2.2%) | 86,433 to 86,471 | reverted by `2a7845b00` |
| `19f275d85` reused `ManualResetValueTaskSourceCore` wait, parent 178.4 / 27.2 / 1057.8 | **179.9 (+0.8%)** | 26.9 (-1.1%) | 1060.4 (+0.2%) | 86,395 to 83,967 (-2.8%) | reverted by `f52832539` |
| `88f8fe8cb` re-arm the receive timer only when the deadline changes, parent 176.3 / 26.9 / 1063.1 | **175.0 (-0.7%)** | 27.1 (+0.7%) | 1058.4 (-0.4%) | 86,378 to 86,264 | reverted by `762335a37` |

No commit reached the 3% bar, so none is kept. Run spreads for bulk were about 164 to 186 µs in every block, so the three changes of -0.9%, +0.8% and -0.7% are inside the noise of the instrument.

**1. Wake before the flush (`d22d02009`).** `CompleteAsync` in the listener called `NotifyStreams` before `FlushAsync`; nothing else moved, so what is staged, when an ACK is generated, and what it holds are unchanged. Warm, the readers' work is not on the critical path that the probe times, and the bulk time did not move. Handshake read +2.2% in that block, which is over the 1% limit on its own and is a second reason to revert. The cold trace did read the ordering (below), as the Phase B2 timeline predicted, but a cold gain does not override a failed warm keep rule.

**2. Reused wait (`19f275d85`).** A `ReadWait` per stream, built on `ManualResetValueTaskSourceCore<bool>` with continuations on the pool, parked readers counted by a generation number so a notify between the buffer check and the park is never missed, a cancellable registration, and a list for a second concurrent reader. `ReadAsync` already completed synchronously when bytes were buffered (it looks at the ring before it waits), so the part of the item that remained was the task source and task allocated on every `Notify`. The change cut all-thread bytes per bulk transfer from 86,395 to 83,967 (-2.8%) on linuxmini and 124,120 to 104,934 (-15%) on Windows, and the 100-byte probe on linuxmini read -1.1%, but bulk time did not move (+0.8%). The Windows probe on this PC, parent against the commit, 5 runs of 5 seconds alternated: bulk 657.7 to 650.9 µs (-1.0%), handshake 2761.5 to 2751.8 µs (-0.4%), 100-byte 51.1 to 52.1 µs (+2.0%). A second 5-run pass of the 100-byte probe read 51.7 to 54.2 µs (+4.8%). A Windows regression above 1% on the 100-byte cell reverts the commit, so it was reverted even though it removed allocation; the all-thread bytes fall is real and is the part of this candidate worth coming back to, for example with a parked-read design whose 100-byte path on Windows is measured first. The parked-read test that the commit added (`AParkedReadCanBeCancelledAndTheStreamKeepsReading`) went with the revert and is in `19f275d85` if it is wanted.

**3. Timer re-arm (`88f8fe8cb`).** `QuicReceiveWait.ArmAt` skipped `TryReset` and `CancelAfter` when the earliest deadline equalled the one already armed and the source had not fired. Bulk -0.7%, no allocation change (86,378 to 86,264). The likely reason is that the earliest deadline is rarely the same from one pass to the next on this path (the loss timer, the pace deadline, the idle deadline and the ACK deadline all move with every packet), but the number of skipped arms was not counted, so that is an inference and not a measurement.

**Cold `probe quic-trace 2000 3000 - 2`** (the 2 ms idle before each transfer, built with `-p:QuicTrace=true`, three runs of each tree; every figure includes the trace's own 15 to 25 µs). Before the first change (`9ca14f386`): transfer wall mean and median 369.4 and 333.0, 359.8 and 322.9, 373.2 and 339.6 µs (means 367.5, medians 331.8); last write end to the reader having all the bytes (mean) 123.7, 112.5, 122.9 µs; receiver listener passes 232.2, 224.4, 233.2 µs; signal-to-read gap 6.4, 6.7, 6.2 µs; 5.5 to 5.7 reader wake-ups; ACK round trip 45.1, 41.2, 44.9 µs; 83,257 bytes per transfer. With only the first commit (`d22d02009`, taken for the record before it was reverted): wall 369.5 and 331.1, 357.3 and 326.9, 354.8 and 326.6 µs (means 360.5, medians 328.2, -1.9% and -1.1%); last write end to reader done 112.2, 105.1, 102.9 µs (mean 106.7, -11%); signal-to-read gap 5.1, 5.6, 5.3 µs; listener passes 236.8, 229.5, 228.7 µs (unchanged). After the kept set: the kept set is empty, so the head has the same source as `9ca14f386` and the first set of numbers stands for it. The ordering change moves the end of the transfer by about 13 µs on the reader's side, but the wall time moved less than the run-to-run spread (about 14 µs between runs of one tree), so the cold cell does not show it either. The cold cost stays where Phase B2 put it: the first listener wake, the send syscalls, and the ACK round trip.

**Verdict.** All three parts are reverted, so candidate 5 is unseen by the Tier 1 rule. The head has the same source as `9ca14f386`, with the revert commits and this record on top. Whether this counts toward the stop rule is for the orchestrator.

#### Phase C candidate 6: send the flight from the drain buffer, without the second copy (reverted)

Parent `52acc64c3`, candidate `8b1ee9708`, reverted by `2e15efd1b`. Tier 1 on linuxmini (governor `powersave`, unchanged): `probe quic-loop managed bulk 5`, `probe quic-loop managed small 5` and `probe quic-handshake managed 5`, the parent and the candidate alternated with the order flipped each run, 5 runs of 5 seconds, each arm built from a clean archive of its commit. No Tier 2 run, no official BenchmarkDotNet run, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs` or `WarmupCount` change, and the eight `WriteAsync` flushes were not coalesced (Phase B2 measured 0.2 µs between them, and the sender ends about 52 µs before the receiver).

Change (`LinuxUdp.Send`): a flight whose datagrams are slices of one array, back to back, which is what `Drain` produces, is pinned with `fixed` and sent from where it lies, for both the segmented send and the `sendmmsg` fallback. Only a flight that is not adjacent is copied into `SendScratch`, as before. The send path was split into the adjacency check and `SendPinned`, which holds the unchanged GSO chunking (a short last datagram, 64 pieces, 65,507 bytes) and the `sendmmsg` fallback. No allocation was added. The Windows send already used the drain buffer in place (`Join`), so it was not touched, and `TITANIUM_UDP_OFFLOAD=0` is unchanged. The commit also added a test case to `QuicWindowsWireTests` for a run that starts part way into its buffer.

| Tier 1 on linuxmini | Parent `52acc64c3` | `8b1ee9708` | Change |
| --- | ---: | ---: | ---: |
| Bulk, µs per 64 KiB transfer, median of 5 | 181.9 (181.9, 173.6, 170.5, 183.1, 182.2) | 177.6 (177.4, 167.0, 177.6, 180.0, 183.9) | -2.4% |
| 100-byte exchange, median of 5 | 27.5 µs | 27.3 µs | -0.7% |
| Handshake, median of 5 | 1061.9 µs | 1061.2 µs | -0.1% |
| All-thread bytes per bulk transfer | about 86,100 to 86,560 | about 86,120 to 86,600 | unchanged |

Bulk fell 2.4%, under the 3% bar, and the run spread of one arm (170.5 to 183.1 µs) is larger than the difference. The short cells did not regress. The 64 KiB copy into `SendScratch` is about 1,200 bytes a datagram in cache, a fraction of a microsecond a datagram, and it is on the sender, which Phase B2 measured as not on the critical path (the receiver is the long pole), so there was little for it to save. Not kept.

Gates on the reverted head: `Titanium.Quic.Tests` Release with `TestCategory!=Slow&TestCategory!=Perf`, with the offload on and with `TITANIUM_UDP_OFFLOAD=0`.

#### Phase C candidate 7: a dedicated listener thread with a blocking wait (reverted)

Parent `68e4575bf`, candidate `1d3d6657b`, reverted by `5d175a129`. Tier 1 on linuxmini (governor `powersave`, unchanged): `probe quic-loop managed bulk 5`, `probe quic-loop managed small 5` and `probe quic-handshake managed 5`, the parent and the candidate alternated, 5 runs of 5 seconds, each arm built from a clean archive of its commit. No Tier 2 run, no official BenchmarkDotNet run, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount` or AES-GCM change.

Change (`ManagedQuicListener`, `UdpSocketTransport`): on the offload-on path (Linux, IPv4, the batch read accepted by its probe) the listener starts one `Thread` instead of the async loop. The thread blocks in `Socket.Poll` (at most 50 ms, or until the next timer), reads what is queued with the existing `ReceiveQueued` batch call, and runs the pass (accept, send, wake) on that same thread. Only the reader notifications leave it, as continuations. No `Task.Wait`, `Task.Result`, `Thread.Sleep`, `Channel` or `Pipe`. A step that does not finish synchronously (a certificate callback, a send that would block) hands the rest of the pass to a continuation, the thread ends, and the continuation starts the next thread, so exactly one reader of the socket exists at any time. The async loop stays for `TITANIUM_UDP_OFFLOAD=0`, Windows, IPv6 and injected listeners. Dispose cancels, closes the socket and awaits a completion source that the last thread sets.

| Tier 1 on linuxmini | Parent `68e4575bf` | `1d3d6657b` | Change |
| --- | ---: | ---: | ---: |
| Bulk, µs per 64 KiB transfer, median of 5 | 170.6 (167.0, 170.6, 169.7, 174.1, 177.9) | 173.1 (173.1, 164.5, 175.0, 179.6, 172.1) | +1.5% |
| 100-byte exchange, median of 5 | 26.8 µs | 28.5 µs | +6.3% |
| Handshake, median of 5 | 1061.5 µs | 1285.4 µs | +21.1% |
| All-thread bytes per bulk transfer | about 86,100 to 86,440 | about 89,190 to 89,890 | +3.9% |

Bulk did not move (the candidate's five runs straddle the parent's), and both short cells regressed well past the 1% limit. The handshake probe opens a listener per handshake, so it pays a thread start and its 245 KB of allocation (parent 125 KB), and the 100-byte exchange pays a poll system call on top of the batch read where the parent's receive was already armed on the socket's readiness.

Cold probe, `probe quic-trace 2000 3000 - 2` (a 2 ms idle before each transfer), one run each, built with `-p:QuicTrace=true`: the parent reads 359.8 µs a transfer with the trace (median wall 327.4 µs) and the candidate 362.4 µs (median 342.2 µs). The first listener wake after the first send start moved from 68.3 µs to 50.6 µs, which is what the candidate was for, but the receiver's busy time and the transfer did not shrink: the wake is earlier and the batches are smaller (5.2 wakes of 10.9 datagrams against 2.9 wakes of 18.7), so the pass work is split into more, smaller passes with more ACKs (5.5 against 4.1). The cold gain on the first wake does not reach the transfer, and the warm rule rejected the change in any case.

Verdict. Reverted, so candidate 7 is unseen by the Tier 1 rule. The source on the head is identical to `68e4575bf` (empty diff), with the candidate and its revert commit on top. This is the third candidate in a row that the Tier 1 rule could not see; whether that counts toward the stop rule is for the orchestrator.

#### Reopened deep phase, Stage A: the receive core takes a batch as a batch (reverted)

Parent `8dd3f9c4a`, candidate `582e2387b`, reverted by `08421f633`. Tier 1 on linuxmini (governor `powersave`, unchanged, `perf_event_paranoid` untouched): `probe quic-loop managed bulk 5`, `probe quic-loop managed small 5` and `probe quic-handshake managed 5`, each arm built from a clean archive of its commit, 5 runs of 5 seconds in a block, two blocks with the arm order flipped. No Tier 2 run, no official BenchmarkDotNet run, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs` or `WarmupCount` change, no AES-GCM change.

Change. The listener handed each queued datagram to its connection's core one at a time, and each datagram entered header-protection removal, the AEAD open, the frame parse and the ring fill on its own. The candidate took a run of short-header datagrams for one connection, as `ReceiveQueued` returned them, as one batch (`QuicConnectionCore.HandleBatch`). Pass one removed header protection and opened each packet in place from the datagram into a 64 KiB per-core scratch (the existing core-owned plaintext buffer, grown once), advancing the replay window as each packet opened so the next packet number decoded against the right largest. Pass two parsed the frames of each packet in packet order. STREAM bytes that continued one another were held as a run and written once: `QuicFlow.AcceptStreamRun` made the checks of `AcceptStream` once for the run, and `QuicReceiveRing.WriteRun` filled the blocks in one pass with one update of the end. Acknowledgement bookkeeping (`Accept`, `inOrder`, `AcknowledgeEliciting`, the hold and the release) stayed per packet and in packet order, so when an acknowledgement is staged and what it holds did not change; a test checked that a batch and the same datagrams one at a time stage the same acknowledgement datagrams by count and size. The routing scan, the connection key and `PathOf` ran once per run instead of once per datagram. A datagram that was not a 1-RTT packet, did not open, was a replay, or belonged to another connection ended the batch before it and went the per-datagram way. No per-datagram pooled array and no full-packet copy came back. Eleven tests (`QuicReceiveCoreBatchTests`: in-order delivery and one acknowledgement, batch against single, a corrupt datagram, a replay, out of order, before the handshake, after a close, and the run against frame by frame at offsets up to past 2 GiB, a gap, a limit and a FIN) and the Quic suite (236 of 236, offload on and `TITANIUM_UDP_OFFLOAD=0`, on Windows) passed; the Perf guard passed on linuxmini. A counter built into a scratch copy showed the path was taken: 226,281 batch calls took 1,134,389 of the 1,350,000 datagrams the listener handled in the probe (84%), about 5 datagrams to a call, and no batch was refused.

| Tier 1 on linuxmini | Parent `8dd3f9c4a` | `582e2387b` | Change |
| --- | ---: | ---: | ---: |
| Bulk, block 1 (parent first), median of 5 | 178.5 µs (162.7, 178.5, 174.8, 183.2, 179.0) | 173.3 µs (172.0, 173.3, 177.7, 173.0, 180.1) | -2.9% |
| Bulk, block 2 (candidate first), median of 5 | 171.6 µs (167.7, 171.0, 171.6, 184.5, 177.1) | 174.3 µs (174.3, 171.3, 173.4, 178.7, 176.8) | +1.6% |
| Bulk, the ten runs together | 175.95 µs | 173.85 µs | **-1.2%** |
| 100-byte exchange, ten runs | 27.0 µs | 27.25 µs | +0.9% |
| Handshake, ten runs | 1070.5 µs | 1072.5 µs | +0.2% |
| All-thread bytes per bulk transfer | 86,445 | 84,767 | -1.9% |

Bulk fell 2.9% in the first block and rose 1.6% in the flipped one, so the two blocks disagree in sign and the ten runs together read -1.2%, under the 3% bar. The short cells stayed inside 1%. The allocation fell about 1.7 KB a transfer (the `PathOf` arrays and the connection key once per run instead of once per datagram), which the bulk time did not follow. Windows, once, managed arm only (this PC, `TITANIUM_QUIC_PLATFORM_LISTENER` unset): parent against candidate in alternation, bulk 576.0 to 562.0 µs, 100-byte 51.3 to 48.3 µs, handshake 2999.0 to 2991.9 µs. That is not a measurement of the change: Windows has no batch read (`ReceiveQueued` returns zero there), so the listener never called the batch entry and the two Windows builds ran the same path; the difference is the run-to-run spread of this PC.

Why it did not move. The sample of the parent put the whole per-datagram receive subtree at 9.2% of active CPU, and 4.8 points of that was `AesGcm.DecryptCore`, which this stage did not touch. What the stage could remove was the rest: about 4.2 points for the routing, the two small bookkeeping loops, the frame parse and the ring fill, about 0.6 µs a datagram. A batch of about 5 datagrams saves the routing and the call entry for four of them and leaves the open, the parse and the copies, which are the same work in either shape; the 1.7 KB fewer bytes allocated show the saving that was there. That saving is about 1 to 2 µs of a 175 µs transfer, which the 3% bar (5 µs) and the 3% run-to-run spread of the probe cannot see. The receiver's cost is in the 35% of active CPU that is `libcoreclr` pool spinning with no managed frame and the kernel half, neither of which a pass structure inside the core reaches.

Verdict. Reverted. The candidate and the tests are in `582e2387b` if the batch entry is wanted again, for example with a larger batch from a larger read.

#### Reopened deep phase, Stage B: managed AES-GCM for packet protection (kept in the code, default per platform)

**Default is per platform now (user decision, 2026-11-30; supersedes the opt-in state below).** Unset `TITANIUM_MANAGED_AESGCM` means managed AES-GCM on Linux, the platform `AesGcm` on Windows, and the platform `AesGcm` on macOS. The reason is the `probe gcm-micro` ratios below (managed / platform): linuxmini 0.358 against 0.703 µs decrypt = 0.51x and encrypt 0.54x, so managed is about twice as fast there; this Windows PC is 1.21x slower on decrypt and 1.41x slower on encrypt, so Windows stays on the platform cipher. macOS is unmeasured (there is no managed-against-platform cipher measurement on macmini), so it stays on the platform cipher and an unmeasured platform is not switched. Two invariants, both asserted in `ThePolicyFollowsThePlatformDefaultTheSwitchTheCpuAndFips`: (1) FIPS is checked first in `QuicManagedAesGcm.PolicyAllows`, before any platform branch, and is hard: FIPS on forces the platform `AesGcm` on every OS, regardless of the platform default and of the switch (the CPU/instruction check is a hard gate as well); (2) the switch is an override in both directions at run time, so one build supports A/B: `1`, `true`, `on` or `yes` forces the managed cipher where the intrinsics exist and FIPS is off (on Windows too), `0`, `false`, `off` or `no` forces the platform cipher everywhere (on Linux too), and unset, empty or any other value keeps the platform default. `PolicyAllows` takes the platform default as an argument (`managedByDefault`) and does not read the OS; the one place that computes it is `QuicManagedAesGcm.ManagedByDefault` (`OperatingSystem.IsLinux()`), so the test asserts Linux, Windows and macOS on one machine. The per-process `_enabled` cache is unchanged. This does not move the official bulk cell: the cipher is a small share of a transfer whose extra cost is cold wake and syscalls (see the perf-sample reading below). Everything after this paragraph in the entry that says "opt-in" or "the default is the user's call" describes the state before this decision.

**Screening state: opt-in.** The managed cipher is no longer the default. It is used only when `TITANIUM_MANAGED_AESGCM` is explicitly `1`, `true`, `on` or `yes` (case-insensitive, trimmed); unset, empty and every other value build the platform `AesGcm`. The CPU check (AES-NI and PCLMULQDQ on x86, AES and AdvSimd on Arm64) and FIPS (`FipsEnvironment.IsEnabled()`) stay hard gates: the switch cannot turn the managed cipher on without the instructions or under FIPS. This is the "flip `PolicyAllows`" option of the correction, not a revert: the code, header protection and every test stay, and the policy-table test and the protector test now assert the opt-in rule (the protector test also checks the real, unforced policy against the environment, so it holds with the switch unset and with `=1`). Why: the only measurement that had been used to justify the default came from a test host. `tests/test.runsettings` attaches the Code Coverage data collector and `tests/Directory.Build.props` sets `RunSettingsFilePath` for every test project, and coverage disables JIT inlining, so the 4.3 µs against 0.3 µs reading below describes no shipped Release code and is not a result. The switch A/B further down is a probe measurement of the whole QUIC loop (`probe quic-loop`, seal and open together, with the loop's wakes and syscalls around them), not of the cipher alone. Every "default" in the entry below describes the policy at `6f647af22` and `5df22fde4`, before this inversion. Which cipher each arm used in those tables: the A/B arms named the switch value, `=1` was the managed cipher and `=0` was `AesGcm`; the "unset" arm of the perf-sample table was the managed cipher because the policy then defaulted on; the parent-against-candidate table compared the platform cipher (parent) with the managed cipher (candidate). The probe now prints the policy (see `probe gcm-micro`).

**gcm-micro (the cipher alone, plain Release console host).** `dotnet benchmarks/Titanium.Managed.Benchmarks/bin/Release/net10.0/Titanium.Managed.Benchmarks.dll probe gcm-micro`, from `1a1426f1a`. This is the normal Release console host of the benchmark project: no test runner, no `RunSettingsFilePath`, no coverage collector (the probe prints `coverage-profiler=(none)`), default JIT settings (`DOTNET_TieredCompilation`, `DOTNET_ReadyToRun` and `DOTNET_TieredPGO` all unset, also printed). It builds `QuicManagedAesGcm.Create(key)` and `new AesGcm(key, 16)` directly (the internal class is reached through the `InternalsVisibleTo` the benchmark project already has, so nothing was made public), checks first that the two agree on the sealed bytes and the opened bytes, warms each implementation for 400 ms plus a pause for tier-up, then times 200,000 calls of Decrypt and of Encrypt on a 1440-byte payload with 21 bytes of associated data, alternating which implementation goes first on each of three passes. Times are microseconds per call; the ratio is managed divided by platform, so below 1.00 the managed cipher is faster.

| Machine | Operation | Managed cipher | Platform `AesGcm` | Ratio (managed / platform) | Passes, managed then platform (µs) |
| --- | --- | ---: | ---: | ---: | --- |
| linuxmini (x64, Linux, runtime 10.0.15, governor `powersave`) | Decrypt, median of 3 | 0.358 µs | 0.703 µs | **0.51** | 0.359 / 0.716, 0.358 / 0.703, 0.358 / 0.702 |
| linuxmini | Encrypt, median of 3 | 0.373 µs | 0.690 µs | **0.54** | 0.377 / 0.702, 0.373 / 0.690, 0.373 / 0.690 |
| This Windows PC (x64, Windows 10.0.26300, runtime 10.0.15) | Decrypt, median of 3 | 0.353 µs | 0.291 µs | **1.21** | 0.379 / 0.291, 0.353 / 0.319, 0.348 / 0.285 |
| This Windows PC | Encrypt, median of 3 | 0.373 µs | 0.266 µs | **1.41** | 0.407 / 0.320, 0.367 / 0.266, 0.373 / 0.259 |

Reading it. On linuxmini the managed cipher takes about half the time of the platform cipher in both directions (0.51 and 0.54), and the three passes agree to within 1% for the managed cipher and 2% for the platform one. On this Windows PC the order is the other way: the managed cipher is 1.21 times slower to decrypt and 1.41 times slower to encrypt than the Windows `AesGcm`, and the passes spread more (decrypt ratio 1.11 to 1.30). The managed cipher costs the same on both machines (0.35 to 0.37 µs); what differs is the platform cipher, 0.70 µs through OpenSSL on linuxmini against 0.27 to 0.32 µs on Windows. Neither machine shows anything near the 14x that the coverage-host number suggested. This table is the first valid cipher-only measurement of Stage B; it does not make the official bulk cell move, and the ceiling stated below still holds.

**Evidence exists; the default is the user's call (decided: per platform, see the paragraph at the top of this entry).** The numbers show the managed cipher clearly faster on linuxmini and slower on Windows. The default was not switched back. It stays opt-in until the user decides, and this record does not decide it. If the user wants the managed cipher on by default, it is a one-line inversion of `QuicManagedAesGcm.PolicyAllows` plus the two tests that assert it.

**Intrinsic support actually printed by the probe** (real `IsSupported` properties, read at run time, not inferred from a model name or `/proc/cpuinfo`):

| Machine | `X86Aes` | `X86Pclmulqdq` | `X86Sse2` | `ArmAes` | `ArmAdvSimd` | `QuicManagedAesGcm.IsSupported` | Cipher a fresh protector got (unset switch) |
| --- | :---: | :---: | :---: | :---: | :---: | :---: | --- |
| linuxmini | True | True | True | False | False | True | `QuicManagedAesGcm` (the run was at `1a1426f1a`, before the inversion; after it, an unset switch builds `AesGcm`, see the check below) |
| This Windows PC | True | True | True | False | False | True | `QuicManagedAesGcm` (same: before the inversion) |

**Check after the inversion (`2ed6d4d50`).** The probe was rebuilt and run again on both machines, one run with the switch unset and one with `TITANIUM_MANAGED_AESGCM=1`. The policy line read `System.Security.Cryptography.AesGcm` (`policy-enabled=False`) with the switch unset and `QuicManagedAesGcm` (`policy-enabled=True`) with `=1`, on linuxmini and on this PC. Those four runs also repeat the timing; medians of 3, managed / platform in µs, decrypt then encrypt: linuxmini unset 0.359 / 0.603 (0.60) and 0.371 / 0.593 (0.63); linuxmini `=1` 0.357 / 0.694 (0.51) and 0.374 / 0.688 (0.54); this PC unset 0.367 / 0.262 (1.40) and 0.393 / 0.256 (1.53); this PC `=1` 0.349 / 0.257 (1.36) and 0.364 / 0.254 (1.43). The switch does not affect the timing (the probe builds both ciphers directly); the spread shows how far one run can move: on linuxmini the platform cipher read 0.60 to 0.70 µs across the runs, so the ratio there is 0.51 to 0.63, and on this PC 1.21 to 1.53. The sign and rough size hold on both machines in every run.

**Unit gates for this change.** `Titanium.Quic.Tests` in Release with `TestCategory!=Slow&TestCategory!=Perf`, one run at a time: this PC and linuxmini each 232 passed, 0 failed with the switch unset, 232 passed with `TITANIUM_UDP_OFFLOAD=0`, and 232 passed with `TITANIUM_MANAGED_AESGCM=1` (the managed-cipher test paths). No soak, no Tier 2, no BenchmarkDotNet, no change to `TlsBenchmarkConfig`, `QuicBenchmarks.cs` or `WarmupCount`.

macmini (arm64) was not run: this probe needs no arm64 machine, so its Arm path is covered only by the unit tests recorded below, not by a cipher timing. `perf_event_paranoid` on linuxmini read -1 when read for this record and was not changed; the governor read `powersave` and was not changed.


Parent `d9984fce9` (source-identical to `8dd3f9c4a`), candidate `6f647af22`. The user's reopen waived the 8% OpenSSL gate. Same Tier 1 screen as Stage A: linuxmini, governor `powersave` unchanged, `probe quic-loop managed bulk 5`, `probe quic-loop managed small 5`, `probe quic-handshake managed 5`, clean archive per arm, 5 runs of 5 seconds a block, two blocks with the arm order flipped. No Tier 2, no official BenchmarkDotNet run.

Change. `QuicManagedAesGcm` is AES-128-GCM on `System.Runtime.Intrinsics` (X86 `Aes` and `Pclmulqdq`; Arm64 `Aes` for the rounds and polynomial multiply for GHASH), no P/Invoke. Counter mode and GHASH run in one pass over the data, four blocks to a reduction (the carry-less products add before the reduction because both are linear). `QuicPacketProtector` uses it for `Seal`, `Open` and the in-place `OpenFrom`, and keeps the `AesGcm` per-direction cache as the fallback. It is used only when the intrinsics exist, FIPS policy is off (`FipsEnvironment.IsEnabled()`) and `TITANIUM_MANAGED_AESGCM` is not `0`, `false`, `off` or `no` (the policy as landed in `6f647af22`; it is inverted to opt-in, see the screening state above); otherwise the protector builds the `AesGcm` it always built. Header protection is unchanged: it is already managed AES-NI (PQ8), so there was nothing to move. Seven tests (`QuicManagedAesGcmTests`): NIST GCM test cases 1 to 4; the 40 valid and the refused Wycheproof AES-GCM vectors of the 128-bit key, 96-bit nonce, 128-bit tag shape (the fixture in `Titanium.Tls.Tests`); every length from 0 to 300 bytes and several associated-data sizes against `AesGcm` in both directions; a flipped bit in the tag, the data, the nonce or the associated data is refused and the plaintext is cleared; wrong sizes and use after dispose throw; the policy table (switch values, CPU support, FIPS) and a protector sealing with one cipher and opening with the other. They pass on this PC (x64), linuxmini (x64) and macmini (arm64, which exercises the Arm path).

One trap in measuring it: the test projects collect code coverage by default, and the coverage profiler turns JIT inlining off. Under it the 1440-byte open took 4.3 µs against `AesGcm`'s 0.3, because no helper inlined. With an empty runsettings file the same loop gives, per 1440-byte open: linuxmini 0.36 µs managed against 0.62 µs `AesGcm`; this PC 0.40 against 0.28. That was a scratch test-host measurement, not a record; the valid cipher-only numbers are the `probe gcm-micro` table in the screening state above, taken in a plain Release console host.

| Tier 1 on linuxmini | Parent `d9984fce9` | `6f647af22` | Change |
| --- | ---: | ---: | ---: |
| Bulk, block 1 (parent first), median of 5 | 182.2 µs (203.9, 182.5, 181.0, 179.5, 182.2) | 153.8 µs (164.1, 153.8, 150.5, 143.3, 155.8) | -15.6% |
| Bulk, block 2 (candidate first), median of 5 | 177.6 µs (170.4, 172.3, 182.5, 177.6, 182.2) | 152.5 µs (152.5, 154.6, 141.6, 145.6, 156.0) | -14.1% |
| Bulk, the ten runs together | 181.6 µs | 153.2 µs | **-15.6%** |
| 100-byte exchange, ten runs | 26.8 µs | 24.7 µs | -7.8% |
| Handshake, ten runs | 1064.7 µs | 1034.8 µs | -2.8% |
| All-thread bytes per bulk transfer | 86,438 | 86,382 | -0.1% |

Both blocks agree in sign and size, the 100-byte and handshake cells improved, and nothing regressed, so it clears the keep rule (bulk down at least 3%, the short cells within 1%). The platform arm on the same machine and build (`TITANIUM_QUIC_PLATFORM_LISTENER=1`, five runs of 5 seconds) had a median of 135.9 µs (137.0, 138.2, 120.0, 135.9, 118.1) and 66.8 KB a transfer, so by these runs the linuxmini bulk cell stands at 153.2 µs managed against 135.9 µs platform. The two readings of that, with the convention named: the parity definition in the README is bulk = managed / platform, which is 153.2 / 135.9 = 1.13 (it was 181.6 / 135.9 = 1.34 before this commit, so lower is better and it fell); the convention at the top of this file is platform median divided by managed median on every cell, including bulk, which is 135.9 / 153.2 = 0.89 (it was 135.9 / 181.6 = 0.75 before), and by that rule 0.89 is still under the 1.00 `PASS` line. Both numbers describe the same improvement; neither says the cell passes. Windows, once, this PC, alternating, managed arm only: bulk 532.1 against 533.4 µs, 100-byte 46.9 against 46.6 µs, handshake 2879.6 against 2850.7 µs, so flat. That fits the microbenchmark: on this PC the Windows cipher is faster than the managed one, and the Windows managed arm is bound by its send path, not the open. The platform arm on this PC was 267 µs (307.0, 267.0, 267.4). That paragraph's reason for leaving the managed cipher on in Windows (it was not slower in the loop probe) is superseded: `probe gcm-micro` shows the Windows `AesGcm` faster than the managed cipher (see above), and the managed cipher is now opt-in on every machine, so `TITANIUM_MANAGED_AESGCM=1` is what turns it on.

Stage B does not close the bulk gap. Its justification was `AesGcm.DecryptCore` at 4.8% of active CPU; the cipher still has to run, so the ceiling is about 8 µs of a ~175 µs warm transfer, and in the official cell it is smaller still because that cell's extra ~101 µs is cold wake and syscalls, which no cipher change touches. The 0.43 official bulk ratio is not a cipher problem, and this entry must not be read as a fix for it. (Read the 8 µs as the decrypt side alone: the switch A/B below measures the whole swap, seal and open together, at about 22 µs on the warm probe. That is a warm-probe figure; the official bulk cell was not run in this unit.)

Constant-time review. The cipher uses AESENC and AESENCLAST (or AESE and AESMC), PCLMULQDQ (or PMULL), XOR, fixed-count shifts and byte shuffles. These do not vary in time with their operands. There are no table lookups and no branch on a key, nonce or data byte; loop bounds and the partial-block path depend only on lengths, which are public. The tag compare is `CryptographicOperations.FixedTimeEquals`, and a failed open clears the plaintext before it returns. The round keys sit in a managed array and are cleared on dispose.

**Switch A/B (same build, `TITANIUM_MANAGED_AESGCM=1` against `=0`).** The table above compares two different builds, so it never exercised the switch. This one does: one clean archive of `5df22fde4` (source-identical to `6f647af22` apart from this file), linuxmini, governor `powersave` unchanged, `probe quic-loop managed bulk 5`, `probe quic-loop managed small 5` and `probe quic-handshake managed 5`, 5 runs of 5 seconds per arm per block, the arms alternated inside each block, two blocks with the order flipped (block 1 switch on first, block 2 switch off first). No Tier 2, no official BenchmarkDotNet run.

Before measuring, the switch was checked to reach the cipher. A scratch build of the same archive (one extra file, not committed, not the measured build) made a real `QuicPacketProtector.FromSecret` and read which cipher field it filled: `TITANIUM_MANAGED_AESGCM=1` built `QuicManagedAesGcm` (`QuicManagedAesGcm.Enabled=True`), `=0` built `System.Security.Cryptography.AesGcm` (`Enabled=False`), unset built `QuicManagedAesGcm`. The perf sample below confirms it in the live probe: with the switch on there is no `AesGcm` frame and no `libcrypto` sample in the warm window; with it off both are there.

| Switch A/B on linuxmini | `=1` (managed cipher) | `=0` (`AesGcm`) | Change |
| --- | ---: | ---: | ---: |
| Bulk, block 1 (on first), median of 5 | 153.0 µs (146.3, 154.2, 153.0, 157.3, 151.7) | 173.2 µs (171.7, 173.2, 173.5, 171.2, 179.8) | -11.7% |
| Bulk, block 2 (off first), median of 5 | 152.5 µs (142.8, 152.8, 151.9, 152.5, 153.7) | 177.1 µs (175.0, 185.3, 181.6, 177.1, 172.4) | -13.9% |
| Bulk, the ten runs together | 152.65 µs | 174.25 µs | **-12.4%** |
| 100-byte exchange, ten runs (blocks: -10.6%, -9.9%) | 24.5 µs | 27.3 µs | -10.3% |
| Handshake, ten runs (blocks: -3.3%, -1.9%) | 1028.6 µs | 1057.0 µs | -2.7% |
| All-thread bytes per bulk transfer, median of ten (range) | 86,403 (86,174 to 86,660) | 86,278 (85,955 to 86,545) | +0.1% |
| All-thread bytes per 100-byte exchange, median of ten | 68,726 | 68,737 | 0.0% |
| All-thread bytes per handshake, median of ten | 124,575 | 124,971 | -0.3% |

Platform arm, same build and session (`TITANIUM_QUIC_PLATFORM_LISTENER=1`, 5 runs of 5 seconds, bulk): median 118.5 µs (139.3, 137.9, 117.6, 117.3, 118.5), 67,458 bytes a transfer (66,830, 66,788, 67,458, 67,697, 67,741). The platform arm is bimodal on this machine (the earlier session read 135.9 µs); against this session's 118.5 µs the managed bulk is 152.65 / 118.5 = 1.29 managed / platform, and 118.5 / 152.65 = 0.78 platform / managed (the file's convention), with the switch off 174.25 / 118.5 = 1.47 and 118.5 / 174.25 = 0.68. Managed allocation stays about 19 KB a transfer above the platform arm either way, so the allocation gate is untouched by the switch.

Verdict on this table alone: **keep**. Bulk is down 12.4% and both blocks agree in sign and size (-11.7%, -13.9%), the 100-byte exchange is down 10.3% in both blocks, the handshake is down 2.7% in both blocks, and allocation is unchanged. The switch carries the improvement: about 21.6 µs of the 28.4 µs the parent-against-candidate table showed for bulk. The remaining difference between the two tables is not explained by this unit (two different sessions, two clean archives); it does not change the verdict.

**Crypto profile row at `5df22fde4`.** `sudo -n perf record -F 5000 -g -p <pid>` on the warm managed bulk probe (`probe quic-loop managed bulk 18`, started with `DOTNET_PerfMapEnabled=1` and `DOTNET_EnableWriteXorExecute=0`; perf attached after 8 s for 6 s, so start-up and tier-0 code are out), plain `sudo -n perf`, `perf_event_paranoid` not changed (it reads -1 on linuxmini now, not 4 as the unit's text assumed), governor `powersave` unchanged. Samples whose stack holds `sched_yield` or `LowLevelLifoSemaphore.Wait` are removed from the denominator, as in the earlier samples; `libcoreclr` pool spinning with no such frame above it stays in. Two perf runs, one process each, the probe reporting 140.7 µs a transfer with the switch on and 172.6 µs with it off while sampled.

| Arm | Active samples | `libcrypto` share | `ERR_clear_error` + `CRYPTO_free` + `cfree` share | `EncryptCore` + `DecryptCore` share |
| --- | ---: | ---: | ---: | ---: |
| `TITANIUM_MANAGED_AESGCM` unset (managed cipher: the default at `5df22fde4`, before the inversion to opt-in) | 128,688 (197,619 taken, 68,931 removed, 34.9%) | 0.00% | 0.02% | 0.00% (no `AesGcm` frame; `QuicManagedAesGcm` is 6.45% inclusive) |
| `TITANIUM_MANAGED_AESGCM=0` (`AesGcm`) | 124,480 (187,356 taken, 62,876 removed, 33.6%) | 10.63% | 6.95% | 12.26% |

How the shares are counted. `libcrypto` is the share of active samples whose leaf frame is in `libcrypto.so.3`. The middle column is the share whose leaf symbol is one of the three (5,092 `ERR_clear_error`, 1,822 `CRYPTO_free`, 1,736 `cfree` in the off arm; 26 `cfree` in the on arm); counted anywhere in the stack it is 7.39% off and 0.02% on. The last column is inclusive: the share of active samples with `AesGcm.EncryptCore` in the stack (6.11%) plus the share with `QuicPacketProtector.Decrypt` in the stack (6.15%), because the JIT inlined `DecryptCore` into its caller in this run and left no `DecryptCore` frame to count; no sample holds both. This reconciles the two earlier figures: the off arm is the old cipher and reads about 10.6% `libcrypto` and about 12% inclusive for the pair, in line with the 9.6% and the 5.5% plus 5.3% of the earlier sample at `863efb239`; the 6.8% with 0.88% and 0.84% in the other earlier table is not reproduced here. The 0.88% and 0.84% fit a self-only count of the managed wrapper frames, which would leave out the native work below them, but this unit did not re-derive that table, so that is a reading and not a finding. The 4.8% that Stage B cites is the `DecryptCore` share alone.

The managed cipher took `libcrypto` from 10.63% to 0.00% of active CPU and the allocator cleanup calls from 6.95% to 0.02%; what is left of the cipher is `QuicManagedAesGcm` at 6.45% inclusive, roughly half of what the pair cost before, so there is no further crypto work worth a slot: even halving the managed cipher would be about 3% of active CPU, under the 8% bar the earlier gate used, and none of it touches the cold wake and syscall cost that the official bulk cell carries.

**Not measured, so no Phase B gate conclusion reads as final from these.**

- Windows `probe quic-floor`: not measured. The process was killed after 318 s with no output, so there is no floor number for this PC. It was not re-run in this unit.
- Two linuxmini log greps: not measured. The remote shell treated the search text as a command, so they returned an error, not a count. They were not re-run in this unit.

### Managed-stack allocation parity (reopened phase item 5)

Gate: managed all-thread bytes per 64 KiB bulk transfer at or below the platform arm, on the same machine, with `TITANIUM_MANAGED_AESGCM` unset. Machine: linuxmini, governor `powersave` (unchanged), `/proc/sys/kernel/perf_event_paranoid` reads -1 (unchanged). Probe: `probe quic-loop managed|platform bulk 5`, `all-thread-bytes-per-op`. Start was `4fbc55dc2`: 86,403 managed against 67,458 platform.

**Where the gap was.** Both arms include one 64 KiB read buffer per transfer that the harness allocates (about 65.5 KB), so the gap is the stack's own bytes: about 20.9 KB managed against about 2.1 KB platform. The split came from the GC allocation tick event (byte-weighted, never count-weighted, which under-weights large arrays) with the harness buffer removed, read at the parent of each commit. Each percentage is of the managed bytes at that parent.

| Contributor | Where | Share at its parent | Cut by |
| --- | --- | --- | --- |
| `Flight[]` growth and `List<Flight>` (three lists per ACK) | `QuicLossRecovery.OnAck`, `DeclareLost` | 25.6% + 1.6% (at `4fbc55dc2`) | `c868bf682` |
| `List<Outgoing>` and `Outgoing[]` per drain | `QuicFlow.TakeReady` | 12.6% + 6.8% (at `4fbc55dc2`) | `03cc2f20c` |
| 56-byte hex string per datagram | `ManagedQuicListener.AcceptDatagramAsync` | 13%, then 24% after the list cuts | `dbb5534b7` |
| `_ackedSendTimes`, never shrunk (also unbounded memory on a long connection) | `QuicLossRecovery` | 21% (at `03cc2f20c`) | `0944c21f3` |
| `Task<bool>` + `TaskCompletionSource<bool>` per notify, `CancellationPromise` per park | `ManagedQuicStream.Notify`, `ReadAsync` | 18.8% + 6.6% + 11.1%, about 2,150 of 5,880 bytes | `d57958375` |
| `GetAddressBytes` twice per datagram (`PathOf`) | client loop, listener | most of the remaining `byte[]` | `4a9fa0a26` |
| `Node<ReceiveBatch>` per `ConcurrentStack` push | `UdpOffloadBatch` | 11% (about 380 bytes) | `a4c05aabe` |
| Async state machine box per waiting receive | `UdpSocketTransport` | 21.3% + 9.1% (610 + 260 bytes) | `b2cc00b69` |
| Async state machine box per waiting read | `ManagedQuicStream.ReadAsync` | about 1 KB of 2,800 | `84726f037` |

**Commits.** Keep rule: bytes per transfer fall and bulk time regresses by no more than 1%, probe `quic-loop managed bulk`, linuxmini, powersave, alternated parent against commit, 5 runs of 5 s; a block that read ambiguous was settled by ten runs (two blocks with the order flipped). Run-to-run spread is about 3%, so a single block of 5 can read a few percent either way on a commit that changes nothing in time.

| Commit | Change | Bytes per transfer (parent to commit) | Bulk time |
| --- | --- | --- | --- |
| `c868bf682` | reuse the three per-ACK lists | 86,351 to 80,515 | -2.2% |
| `03cc2f20c` | reuse the `TakeReady` list | 80,740 to 76,488 | -0.2% and -2.9% (two blocks) |
| `dbb5534b7` | route a datagram without a hex string (stack hex, alternate lookup) | 76,418 to 73,729 | -3.8% |
| `dcb888c43` | trim `_ackedSendTimes` from 32 entries, on every ACK | 73,963 to 71,535 | +1.2% and +2.0%, ten runs +1.7%: reverted by `48d897e0e` |
| `0944c21f3` | the same trim, once the list passes 256 entries | 73,831 to 71,592 | ten runs -0.7% (single blocks +4.6% and +3.1%, the noise of that session) |
| `d57958375` | reader parked on a reused `IValueTaskSource<bool>` (re-applies `19f275d85`) | 71,457 to 69,090 | -2.8%, -2.0% against the flipped block |
| `4b20f9885` | pooled async method builder for `ReadAsync` | 69,062 to 68,065 | +5.5% and +2.9%, ten runs +3.9%: reverted by `2b07bee84` |
| `4a9fa0a26` | session path built once per remote end point | 69,069 to 68,851 | -2.2% |
| `a4c05aabe` | receive batches in 32 fixed slots, not a `ConcurrentStack` | 68,837 to 68,433 | ten runs +0.4% |
| `b2cc00b69` | `ReceiveOp`, a reused `IValueTaskSource<UdpReceived>` per transport | 68,426 to 67,478 | ten runs +0.75% |
| `84726f037` | `ReadOp`, a reused `IValueTaskSource<int>` per stream | 67,492 to 66,320 | -0.6% |

**Why the two reverts.** `dcb888c43` walked every `_flight` list for the oldest send time on each ACK once the list passed 32 entries, which read +1.7% over ten runs; the same trim paid once per 256 entries (`0944c21f3`) kept. `4b20f9885` rents the box from a shared pool on the calling thread and returns it on the pool thread that resumes the read; it saved about 1,000 bytes and cost +3.9% over ten runs. The cause was not diagnosed, the cross-thread rent and return is the suspect. The `ReadOp` of `84726f037` rents nothing from a shared pool and does not have that cost. `PathOf` (`af1ea9f39`) and the ID-bytes connection key (`3e46e1186`) were read before starting and not re-landed in their reverted form: the path is memoised per remote reference instead, and the connection table keeps its string keys.

**Result.** Five alternated runs at `84726f037`: managed 66,289 to 66,333 (spread 44 bytes), platform 66,776 to 67,777 (bimodal, the lower mode about 66.8 KB). The platform arm's own caller-thread floor is 66,392. Managed is below every platform reading, by 440 bytes at the closest. Bulk time, a direct alternated block of 5 against `4fbc55dc2`: 171.8 us against 174.2 us (-1.4%, inside the 3% spread), bytes 86,206 to 66,311 (-23.1%).

**Guard.** `QuicParityGuardTests.Bulk_AllocatesNoMoreThanThePlatformStack` (`TestCategory=Perf`, not in the unit job). The limit is the platform median measured in the same run, three alternated rounds per arm, 3 s warmup then 300 transfers of 64 KiB (client writes 8 KiB chunks, the peer reads all of it, one way, one stream, the benchmark cell's shape). It reports itself inconclusive, with the reason, on Windows, when `TITANIUM_QUIC_PLATFORM_LISTENER` is not 1, when platform QUIC is unsupported, and when `TITANIUM_MANAGED_AESGCM` is set. Without the harness's shared read buffer the numbers are managed 288 to 296 against platform 760 to 2,268; at `4fbc55dc2` the guard fails (17,519 against 2,204). It passed 10 of 10 on linuxmini.

**Open finding, not from this work.** Echoing each 64 KiB back on the same stream (write 64 KiB, read 64 KiB, the peer reads 64 KiB and writes it back) runs about six times slower on the managed stack than the one-way cell (about 1 ms against 170 us per transfer) and timed out at the 60 s budget after 900 to 2,300 transfers in most runs of the first version of the guard (the diagnostic reads closed=False on both ends, so the connection was alive and a transfer made no progress). It also times out at `4fbc55dc2` and at `b2cc00b69`, so the new read path did not cause it. The existing `BulkEcho_DoesNotGetMoreExpensiveAsTheConnectionLives` runs only 200 round trips and does not reach it. Not investigated here.

**The echo stall, diagnosed and fixed (bug ledger BH2-7; a product defect, not the harness and not flow control).** Reproduced with the existing `Echo` and `WriteAndRead` helpers of `QuicParityGuardTests`, run for more round trips than the 200 of `BulkEcho_DoesNotGetMoreExpensiveAsTheConnectionLives`. On linuxmini (governor `powersave`) it stalled at round 475, 638, 1,041, 1,678, 1,770, 2,186 and 2,239 in seven runs. On this Windows PC it did not stall in 30,000 round trips (2 ms each, linear; the 60 s budget ran out at round 30,000 of 40,000). `dotnet-stack report` on the hung test host showed every thread idle in the pool, in the test's wait, or on the timer thread, so progress stops at an await that never completes, not at a lock or a spin. A stall report of both cores at the stop (stream offsets, send credit, congestion window, bytes in flight, loss deadlines) showed the same state in each run. The client had received every byte the server had framed. The server had credited 9,179 to 13,608 more bytes than it had framed (`ready` in the report) because its congestion window was full, with 46 to 414 packets in flight and none acknowledged, and its probe deadline overdue by about a minute with the probe count still 0. Flow control was not the limit: the stream and connection limits were each more than 500 KiB ahead of the data sent. A phase marker in `ManagedQuicListener.RunAsync` put the loop at `await next.ConfigureAwait(false)`, on a receive that was posted at the end of the previous batch and carried across the loop top, armed for 31 to 49 ms, with no pass after that for the rest of the minute. That await is where progress stops. The cause is `QuicReceiveWait.Arm`, which called `CancellationTokenSource.TryReset()`. `TryReset()` returns true and drops every callback registered on the source (checked in a few lines of `dotnet fsi`: register a callback, `TryReset()` is true, `CancelAfter(50)`, the callback never runs). The carried receive had registered its cancellation on that source, so after `Arm` neither the timer nor the outer token could cancel it, and the loop woke only for a datagram. When the last datagram or acknowledgement of a flight is lost, no datagram comes, the probe timer never runs, and the connection sits with a full window until the idle timeout, which these tests leave off. The loss is not rare here: the server declared 10,272 packets lost out of about 150,000 at the stall, about 7 percent, which is the loopback receive buffer overflowing under a 64 KiB burst. `TryReset` came in with `56773662d` and the carried receive with `1b94cd88b`, both before `4fbc55dc2` and `b2cc00b69`, which is why those stalled too. The fix is in `QuicReceiveWait.Arm`: it replaces the source only after it fired, and otherwise moves the one timer with `CancelAfter` (infinite for no timer), which keeps the registrations of a pending receive. After the fix the same test passed 12,000 round trips five times in a row on linuxmini, and the new 8,000 round trip test passes there where it stalled at round 993 before the fix. The three `Arm_WhileAReceiveIsPending` unit tests fail before the fix on Windows and on linuxmini and pass after. Not measured: the cost of one `CancelAfter` against one `TryReset` plus `CancelAfter` per pass is not benchmarked here. A second possible hazard is a deadline that application code creates by sending while the listener loop sleeps on an older one. It was not seen as a stall in these runs and is not changed.

**Flaky unit test, not from this work.** `ALiveConnectionRaisesItsDatagramSizeToTheCapOnLinuxAndOnlyThere` fails about 8 to 10% of runs on linuxmini (2 of 25 at `4fbc55dc2`, 3 of 30 at `b2cc00b69`). A re-run passes.

### Cold re-judge of two reverted wake candidates (reopened phase item 4)

Phase B2 showed that the official `Bulk64KiB` cell is a cold pass (first listener wake, send syscall, batch read and ACK round trip all cost more after an idle gap), so two candidates that were reverted on warm numbers alone were re-implemented from the current code as new commits and judged with the cold trace carrying the decision. Rule used for both: keep when `probe quic-trace 2000 3000 - 2` (three runs, parent and candidate alternated, built with `-p:QuicTrace=true`) improves the transfer wall or median by at least 3% with the same sign in every run, provided no warm cell regresses by more than 2% on bulk and the handshake change is explained; revert when cold and warm disagree the other way or when cold is inside the run-to-run spread. Machine: linuxmini, governor `powersave` and `perf_event_paranoid` untouched, each arm built from a clean archive of its commit, warm probes `probe quic-loop managed bulk|small 5` and `probe quic-handshake managed 5`, 5 runs of 5 seconds with the arm order flipped each run. No official BenchmarkDotNet, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount` or `OperationsPerInvoke` change. The cold trace itself costs 15 to 25 µs, so every cold figure is that much high, and at this HEAD the cold transfer reads about 335 µs (Phase B2 read 440 µs at an older tree), so the percentages below are against the figure the same build gives today.

#### Cold re-judge, candidate A: wake the readers before the ACK flush (reverted)

Parent `c9cca1001`, candidate `9b8863406`, reverted by `75339951c`. Change: `ManagedQuicListener.CompleteAsync`, which `CompleteBatchAsync` runs for every connection touched, calls `NotifyStreams` before `FlushAsync` instead of after it. What is staged, and when the acknowledgement is generated and held, is unchanged. All-thread bytes per transfer did not change (66,396 to 66,345).

| Warm Tier 1 on linuxmini, 5 runs of 5 s, flipped order | Parent `c9cca1001` | `9b8863406` | Change |
| --- | ---: | ---: | ---: |
| Bulk, µs per 64 KiB, median (runs) | 147.8 (159.1, 147.8, 144.2, 141.7, 156.2) | 135.4 (135.4, 141.5, 132.6, 130.7, 143.0) | -8.4% |
| Bulk, second block, candidate first, median (runs) | 141.8 (141.3, 143.7, 141.8, 146.8, 140.1) | 135.2 (132.9, 135.2, 135.2, 146.4, 139.4) | -4.7% |
| Bulk, the ten runs together | 144.0 | 135.3 | -6.0% |
| 100-byte exchange, median | 23.9 µs | 23.7 µs | -0.8% |
| Handshake, median | 1020.5 µs | 1020.0 µs | 0.0% |

| Cold `probe quic-trace 2000 3000 - 2`, three runs (µs, mean of 2,000 transfers unless a count) | Parent run 1 / 2 / 3 | `9b8863406` run 1 / 2 / 3 | Change |
| --- | ---: | ---: | ---: |
| Transfer wall, mean | 345.2 / 334.2 / 333.8 (mean 337.7) | 334.1 / 332.0 / 336.3 (mean 334.1) | -1.1% |
| Transfer wall, median transfer | 313.6 / 299.6 / 303.1 (mean 305.4) | 299.6 / 298.8 / 301.9 (mean 300.1) | -1.7% |
| Last write end to the reader having all the bytes | 125.3 / 115.8 / 112.9 (mean 118.0) | 105.1 / 98.3 / 119.3 (mean 107.6) | -8.8% |
| Receiver busy | 229.1 / 222.3 / 223.6 | 224.0 / 225.0 / 226.2 | flat |
| Listener wakes, datagrams per wake | 2.9 / 2.9 / 2.9, 18.6 | 2.9 / 3.0 / 2.9, 18.4 to 18.7 | same |
| Signal-to-read gap | 7.6 / 7.6 / 8.4 | 7.4 / 6.7 / 7.3 | -8% |
| ACK round trip | 47.7 / 42.4 / 43.1 | 44.4 / 40.4 / 48.2 | flat |

Reverted. The cold trace reproduces what the first attempt saw: the reader has every byte about 10 µs sooner (118.0 to 107.6 µs, against 119.7 to 106.7 µs before). That gain does not reach the transfer. The wall moves 1.1% and the median 1.7%, the parent's own three runs span 11.4 µs (3.4%), and run 3 of the candidate is slower than run 3 of the parent, so the sign is not consistent either. Cold is inside the run-to-run spread, which the decision rule reverts on. The warm bulk probe read -6.0% over ten runs (the first attempt read -0.9%), which is larger than anything the one-line reorder can plausibly buy against a cold gain of 1 to 2%, and is not what the cold cell shows; a warm gain that the cold cell does not carry does not keep a candidate under this rule. Handshake and 100-byte did not move. The candidate is not to be retried another way; the ordering is already recorded as a 10 µs gain on the reader's side only.

#### Cold re-judge, candidate B: a dedicated listener thread with a blocking wait (reverted)

Parent `813f969ae` (the revert of candidate A; its source is the same as `c9cca1001`), candidate `2b695f082`, reverted by `a8b5fcdaf`. Change, re-written from the current code and not by restoring `1d3d6657b`: on the offload path (Linux, IPv4, batch read accepted by its probe) `ManagedQuicListener` starts one `Thread` instead of the async loop. The thread blocks in `Socket.Poll` (at most 50 ms, or until the next timer), takes what is queued with the existing `ReceiveQueued`, and runs accept, wake and send on that same thread. The batch is held as it arrives: after the first read the thread reads again without blocking until the queue looks empty or 32 datagrams are in, and only then wakes the readers and sends, so there is no extra wait mid-flight. A step that does not finish synchronously (certificate callback, a send that would block) hands the rest of the pass to a continuation, the thread ends and the continuation starts the next one, so one reader of the socket exists at any time; a socket that reports readable and returns nothing four times in a row hands over to the async loop. The async receive path (`RunAsync`, `ReceiveAsync`) was not changed and is still the path for `TITANIUM_UDP_OFFLOAD=0`, Windows, IPv6 and injected listeners. No `Task.Wait`, `.Result`, `Thread.Sleep`, `Channel` or `Pipe`; `BannedSymbols.txt` is unchanged.

| Warm Tier 1 on linuxmini, 5 runs of 5 s, flipped order | Parent `813f969ae` | `2b695f082` | Change |
| --- | ---: | ---: | ---: |
| Bulk, µs per 64 KiB, median (runs) | 144.6 (144.6, 149.2, 145.6, 143.2, 138.8) | 128.9 (134.7, 134.6, 125.7, 127.5, 128.9) | -10.9% |
| 100-byte exchange, median (runs) | 23.8 µs (23.6, 23.8, 24.4, 23.8, 23.5) | 26.1 µs (26.3, 25.7, 26.2, 26.1, 25.6) | +9.7% |
| Handshake, median (runs) | 1021.4 µs (1021.4, 999.1, 1027.7, 1008.2, 1038.7) | 1257.0 µs (1261.4, 1265.5, 1247.0, 1249.8, 1257.0) | +23.1% |
| All-thread bytes per handshake | 120,815 | 246,848 | +126 KB |
| All-thread bytes per bulk transfer | 66,382 | 66,336 | -0.1% |

| Cold `probe quic-trace 2000 3000 - 2`, three runs (µs, mean of 2,000 transfers unless a count) | Parent run 1 / 2 / 3 | `2b695f082` run 1 / 2 / 3 | Change |
| --- | ---: | ---: | ---: |
| Transfer wall, mean | 336.7 / 347.8 / 339.0 (mean 341.2) | 343.2 / 328.1 / 335.9 (mean 335.7) | -1.6% |
| Transfer wall, median transfer | 298.1 / 317.4 / 302.2 (mean 305.9) | 314.7 / 300.2 / 305.8 (mean 306.9) | +0.3% |
| Last write end to the reader having all the bytes | 123.6 / 116.9 / 120.9 | 118.6 / 102.0 / 119.5 | -6% |
| First listener wake after the first send start | 29.3 / 30.6 / 30.8 | 28.1 / 26.2 / 27.1 | -10% |
| Receiver listener wakes | 2.9 / 2.9 / 2.9 | 4.7 / 5.0 / 4.9 | +68% |
| Datagrams per listener wake | 18.4 / 18.8 / 18.6 | 13.5 / 12.7 / 13.2 | -30% |
| Receiver busy | 221.3 / 233.0 / 225.1 | 199.6 / 193.9 / 199.5 | -13% |
| ACK datagrams sent by the receiver | 4.5 / 4.3 / 4.4 | 5.0 / 5.3 / 5.2 | +17% |
| Batch-read time inside the passes (µs) | 12.1 / 12.6 / 11.8 | 32.2 / 31.9 / 32.9 | about 2.7x |
| ACK round trip | 45.6 / 44.1 / 43.9 | 41.8 / 35.9 / 40.7 | -10% |

Reverted. The thread does what it was for: the first wake is 3 to 4 µs earlier (about 10%), and the receiver is busy 13% less in total. The transfer does not move: wall mean -1.6%, median +0.3%, parent run 1 to run 2 differ by 11 µs, and the candidate is slower than the parent in run 1 and faster in runs 2 and 3, so cold is inside the run-to-run spread and not consistent in sign. The batch splits even with the hold. The likely reason, an inference from the Phase B2 timeline and not a separate measurement: the sender hands the receiver a burst of about 8 datagrams per `sendmmsg` about every 24 µs, a thread that is already running drains a burst in about 18 µs (2.2 µs a datagram), the queue looks empty before the next burst, and the batch ends there. So the thread takes 4.8 wakes of 13.1 datagrams where the pool wake takes 2.9 of 18.6, with 0.7 more ACK datagrams, a longer batch-read total (a read that comes back empty is a system call too) and one more poll for each wake. Holding the batch any longer needs a wait inside the pass, which is the poll-again-mid-flight that the constraint rules out, so the split cannot be avoided without that and the candidate is not landed.

Warm, the same pattern as the first attempt (`1d3d6657b`: bulk +1.5%, 100-byte +6.3%, handshake +21.1%): the handshake probe opens a listener per handshake, so every handshake pays one thread start (+236 µs, +23.1%) and the thread's own allocation (+126 KB a handshake); that cost is expected for any dedicated thread per listener and is the explanation the rule asked for. The 100-byte exchange pays +9.7% for a `poll` system call before every batch read where the async loop's receive is already armed on the socket's readiness. Bulk reads -10.9% warm, the same direction the cold wake moved, but only the first wake and the receiver's busy time improve, not the transfer. Both warm short cells regress well past 1%, cold is inside its spread, and the batch is split, so the rule reverts it. It is not to be retried another way.

### Tier 2 after the deep redesign and allocation parity

The official Tier 2 verdict for `3fa337697`, the finish of the deep redesign plus the allocation parity work. **The official bulk cell moved and still does not pass.**

Method, unchanged from the two-tier rule above. linuxmini, governor `powersave` (confirmed before and after every launch, never changed), .NET 10.0.15 on 12 logical and 6 physical cores of an AMD Ryzen 5 7640HS, Ubuntu 26.04.1 LTS, kernel `7.0.0-44-generic`, SDK 10.0.404; `/proc/sys/kernel/perf_event_paranoid` read -1 and was not changed. Three separate process launches of the official cells, Release, `--filter "*Quic*"`, built with `$HOME/.dotnet/dotnet build benchmarks/Titanium.Managed.Benchmarks -c Release` and run as `$HOME/.dotnet/dotnet run --project benchmarks/Titanium.Managed.Benchmarks -c Release --no-build -- --filter "*Quic*"`, with `$HOME/.dotnet` on `PATH` as well as in `DOTNET_ROOT` or the child process BenchmarkDotNet builds is skipped with "BenchmarkDotNet requires dotnet SDK to be installed". `TITANIUM_QUIC_PLATFORM_LISTENER=1` was exported for the platform arm in every launch. `TITANIUM_MANAGED_AESGCM` was **unset**, because the shipped Linux default is now the managed cipher and that is what must be measured: `probe gcm-micro` on this tree reads `fresh-protector-cipher=QuicManagedAesGcm policy-enabled=True` with the switch unset, so the managed cells below carry the managed AES-GCM. `TITANIUM_UDP_OFFLOAD` was unset (offload on), `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` and `TITANIUM_SOAK_SECONDS` were not set, and every socket is a loopback ephemeral port. `TlsBenchmarkConfig` is unchanged (1 warm-up, 10 iterations, `InvocationCount=1`, `UnrollFactor=1`, `LaunchCount=1`), `QuicBenchmarks.cs` is unchanged, `WarmupCount` is unchanged, and no `OperationsPerInvoke` was added.

**Run medians, µs, as BenchmarkDotNet reported them** (the `Median` column of each run's summary):

| Launch | Bulk managed | Bulk platform | Handshake managed | Handshake platform | 100-byte managed | 100-byte platform |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 240.5 | 163.8 | 1155 | 1645 | 28.81 | 41.58 |
| 2 | 360.7 | 157.8 | 1147 | 1959 | 26.87 | 43.11 |
| 3 | 245.7 | 160.4 | 1151 | 1823 | 27.24 | 54.48 |
| **median of the three** | **245.7** | **160.4** | **1151** | **1823** | **27.24** | **43.11** |

**Ratios at the median of the run medians**, latency cells platform over managed and bulk managed over platform, per the README parity definition:

| Cell | Managed (µs) | Platform (µs) | Ratio | Bar | Verdict |
| --- | ---: | ---: | ---: | --- | --- |
| Handshake | 1151 | 1823 | **1.584** | at least 1.00 | pass |
| 100-byte | 27.24 | 43.11 | **1.583** | at least 1.00 | pass |
| Bulk 64 KiB | 245.7 | 160.4 | **0.653** | at least 0.98 | **fail** |

The bulk ratio per launch, platform over managed, is 0.681, 0.437 and 0.653. All three are below 0.98, so the 0.98 to 1.00 overlapping-interval band does not apply; launch 2 is the loose one (the managed 99.9% half-interval is 163.9 µs around a mean of 349.2 and the platform's is 112.0 µs around 192.1, so those intervals do overlap) and its ratio is 0.437, which is far outside the band regardless. The handshake per-launch ratios are 1.424, 1.708 and 1.584, and the 100-byte ones are 1.443, 1.604 and 2.000.

**Allocated per 64 KiB transfer** (MemoryDiagnoser, the `Allocated` column of the bulk cell, managed bytes on the benchmark thread):

| Launch | Managed | Platform |
| ---: | ---: | ---: |
| 1 | 67.63 KB | 66.71 KB |
| 2 | 66.23 KB | 66.41 KB |
| 3 | 67.27 KB | 68.66 KB |
| **median of the three** | **67.27 KB** | **66.71 KB** |

**What it says.** Read against the previous Tier 2 (bulk 0.429, managed 322.9 µs against platform 138.4 µs), the official bulk cell plainly moved: the ratio is 0.653 against 0.429, the managed median fell from 322.9 to 245.7 µs (-23.9%) and the platform median rose from 138.4 to 160.4 µs, on a session in which the handshake and 100-byte cells pass as they did before. So the deep redesign and the allocation work bought about 52% of ratio on the one cell that was failing, and **linuxmini bulk still does not pass**, because 0.653 is well below the 0.98 floor and outside the noise band. Against the warm probe on the same tree and session (`probe quic-loop` bulk, both arms, three alternated rounds of 5 s, governor `powersave`), managed reads 145.9, 145.7 and 146.0 µs (median 145.9) and platform 136.4, 117.2 and 117.0 µs (median 117.2), so the warm bulk ratio is 0.803; the platform's first round is the cold one and its settled 117 µs is the figure to compare, which is why the probe's platform median is used and not its 136.4 outlier. The official cell therefore sits 0.15 of ratio below the warm probe and its managed median 99.8 µs above the probe's, which is the asymmetry recorded above: `Bulk64KiB` has no `OperationsPerInvoke` and pays the whole cold start, about +101 µs, on every invocation, while the handshake and 100-byte cells amortise 5 and 50 operations. Allocation parity does not hold at the median on this cell either: 67.27 KB managed against 66.71 KB platform, about 573 bytes above, although managed was below the platform arm in two of the three launches (66.23 against 66.41 KB, and 67.27 against 68.66 KB) and above only in launch 1; about 64 KB of each figure is the harness's own 65,536-byte read buffer, so the stack's own share is roughly 3.3 KB managed against 2.8 KB platform, and the warm probe's all-thread bytes per transfer, which include the same buffer, read 66,394, 66,384 and 66,366 managed against 66,756, 67,722 and 67,684 platform. The `QuicParityGuardTests` reading recorded in the section above is unchanged and is not re-judged here.

No product code changed for this record. No `TlsBenchmarkConfig`, `QuicBenchmarks.cs` or `WarmupCount` change, no `OperationsPerInvoke`, no soak variable, no `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK`, no CI dispatch, no Inspector default flip, and no further candidate was started.

### Tier 2 on Windows after the deep redesign

The official Windows Tier 2 verdict at `35742a54b`, the finish of the deep redesign plus the allocation parity work, run on this Windows PC. **The official Windows bulk cell moved and still does not pass.**

Method, unchanged from the two-tier rule above. This PC: AMD Ryzen 5 7640HS, 6 cores and 12 logical processors, Windows 11 build `26300.10075` (`DisplayVersion` 26H2; the registry's `ProductName` still reads the stale "Windows 10 Pro" string), .NET 10.0.15 on SDK 10.0.404, `X64 RyuJIT AVX-512F+CD+BW+DQ+VL+VBMI`, concurrent workstation GC, BenchmarkDotNet 0.14.0. Three separate process launches of the official cells, Release, `--filter "*Quic*"`, each a fresh invocation of `benchmarks\Titanium.Managed.Benchmarks\bin\Release\net10.0\Titanium.Managed.Benchmarks.exe`, the apphost that carries the `Titanium.QuicPlatformListen.BenchmarkApphost` allow rule, so the listen is on that image and not on a `dotnet` proxy. `TITANIUM_QUIC_PLATFORM_LISTENER=1` was set for the platform arm in every launch. Both inbound UDP allow rules of group `Titanium managed stack` were confirmed present and enabled before the first launch and were unchanged after the last, with no block rule and no firewall prompt. `TITANIUM_MANAGED_AESGCM` was **unset**, because the shipped Windows default is now the platform `AesGcm` and that is what must be measured: `probe gcm-micro` on this tree and this PC reads `fresh-protector-cipher=System.Security.Cryptography.AesGcm policy-enabled=False` with the switch unset, so the managed cells below carry the platform AES-GCM on both arms. `TITANIUM_UDP_OFFLOAD` was unset (Windows offload on), `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` and `TITANIUM_SOAK_SECONDS` were not set, and every socket is a loopback ephemeral port. `TlsBenchmarkConfig` is unchanged (1 warm-up, 10 iterations, `InvocationCount=1`, `UnrollFactor=1`, `LaunchCount=1`), `QuicBenchmarks.cs` is unchanged, `WarmupCount` is unchanged, and no `OperationsPerInvoke` was added.

**Run medians, µs, as BenchmarkDotNet reported them** (the `Median` column of each run's summary; the handshake cell is 5 handshakes per invocation and the 100-byte cell is 50 exchanges per invocation, as the cells are defined):

| Launch | Bulk managed | Bulk platform | Handshake managed | Handshake platform | 100-byte managed | 100-byte platform |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 757.4 | 338.2 | 2322 | 4433 | 66.22 | 89.65 |
| 2 | 747.9 | 333.5 | 2377 | 4541 | 64.18 | 91.87 |
| 3 | 742.0 | 363.3 | 2336 | 4511 | 65.40 | 82.20 |
| **median of the three** | **747.9** | **338.2** | **2336** | **4511** | **65.40** | **89.65** |

**Ratios at the median of the run medians**, latency cells platform over managed and bulk managed over platform, per the README parity definition:

| Cell | Managed (µs) | Platform (µs) | Ratio | Bar | Verdict |
| --- | ---: | ---: | ---: | --- | --- |
| Handshake | 2336 | 4511 | **1.931** | at least 1.00 | pass |
| 100-byte | 65.40 | 89.65 | **1.371** | at least 1.00 | pass |
| Bulk 64 KiB | 747.9 | 338.2 | **0.452** | at least 0.98 | **fail** |

The bulk ratio per launch, managed over platform, is 0.447, 0.446 and 0.490. All three are below 0.98 and outside the 0.98 to 1.00 overlapping-interval band, so the allowance does not apply: in launch 1 the managed 99.9% interval is 692.1 to 822.1 µs against the platform's 296.0 to 381.8 µs, in launch 2 they are 611.7 to 957.3 µs against 306.7 to 354.0 µs, and in launch 3 678.7 to 788.6 µs against 342.1 to 386.0 µs, which do not overlap in any launch. The platform bulk median is tight across the three launches (338.2, 333.5, 363.3 µs); the managed bulk median spans 742.0 to 757.4 µs. The handshake per-launch ratios are 1.909, 1.910 and 1.931, and the 100-byte ones are 1.354, 1.431 and 1.257.

**Allocated per 64 KiB transfer** (MemoryDiagnoser, the `Allocated` column of the bulk cell, managed bytes on the benchmark thread):

| Launch | Managed | Platform |
| ---: | ---: | ---: |
| 1 | 75.60 KB | 67.46 KB |
| 2 | 67.61 KB | 67.67 KB |
| 3 | 66.64 KB | 67.18 KB |
| **median of the three** | **67.61 KB** | **67.46 KB** |

**What it says.** Read against the earlier Windows Tier 2 (bulk 0.408, managed 861.0 µs against platform 351.3 µs), the official Windows bulk cell moved a little but not usefully: the ratio is 0.452 against 0.408 (+10.8% of ratio), the managed median fell from 861.0 to 747.9 µs (-13.1%) and the platform median read 338.2 against 351.3 µs, on a session in which the handshake and 100-byte cells pass with more room than before (1.931 and 1.371 against 1.878 and 1.142). So the deep redesign and the allocation work bought about 11% of ratio on the failing cell, far less than the 52% they bought on linuxmini, and **the official Windows bulk cell still does not pass**, because 0.452 is well below the 0.98 floor and outside the noise band in every launch. Allocation parity nearly holds at the median on this cell but does not strictly meet the at-or-below bar: 67.61 KB managed against 67.46 KB platform, about 154 bytes above, which sits inside the run-to-run spread — managed is below the platform arm in launches 2 and 3 (67.61 against 67.67 KB, and 66.64 against 67.18 KB) and above only in launch 1 (75.60 against 67.46 KB, the one loose reading). About 64 KB of each figure is the harness's own 65,536-byte read buffer, so the stack's own share is roughly 3.6 KB managed against 3.5 KB platform, and the two arms are level to within 0.2%. The managed bulk median is also still about 2.2x the platform's and the ratio sits near the 0.41 to 0.51 range the earlier Windows records reported, which matches the recorded asymmetry: `Bulk64KiB` has no `OperationsPerInvoke` and pays the whole cold start on every invocation, where the handshake and 100-byte cells amortise 5 and 50 operations.

No product code changed for this record. No `TlsBenchmarkConfig`, `QuicBenchmarks.cs` or `WarmupCount` change, no `OperationsPerInvoke`, no soak variable, no `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK`, no `TITANIUM_MANAGED_AESGCM`, no CI dispatch, no Inspector setting flipped, no candidate started, and the two `Titanium.QuicPlatformListen` allow rules were not touched.

### Phase F1: the fair bulk cell, measured

**The bulk reference changed shape at `dbf4ffcc1`. Never compare a bulk number from this section, or any later one, with a bulk number taken before `dbf4ffcc1`.** Before that commit `Bulk64KiB` was one cold 64 KiB transfer per invocation. From `dbf4ffcc1` it is 16 back-to-back 64 KiB transfers on the connection opened in setup, reported per transfer. The handshake and 100-byte cells did not change shape. The committed baselines under `src/Titanium.Quic/design/perf-baselines/` were regenerated for this shape (`local-windows` and `linuxmini`); the `macmini` folder and the two older `linuxmini*.md` notes carry a shape note and were not re-measured.

Method. This PC (Windows 11 build `26300.10075`, AMD Ryzen 5 7640HS, 6 cores and 12 logical processors, .NET 10.0.15 on SDK 10.0.404) and linuxmini (Ubuntu 26.04.1 LTS, kernel `7.0.0-44-generic`, the same CPU model, .NET 10.0.15 on SDK 10.0.404, governor `powersave` before and after every launch and never changed, `perf_event_paranoid` -1 and unchanged). Tree `dbf4ffcc1`; linuxmini ran in a separate clean detached worktree, built with `$HOME/.dotnet/dotnet` and measured with `$HOME/.dotnet` on `PATH` as well as in `DOTNET_ROOT`, and the worktree was removed afterwards. Three separate BenchmarkDotNet process launches per machine of `--filter "*Quic*"`, Release, and every figure below is the median of the three run medians. On Windows each launch is the apphost `benchmarks\Titanium.Managed.Benchmarks\bin\Release\net10.0\Titanium.Managed.Benchmarks.exe` (it carries the `Titanium.QuicPlatformListen.BenchmarkApphost` allow rule; both inbound UDP allow rules were present and enabled before and after, no firewall prompt). `TITANIUM_QUIC_PLATFORM_LISTENER=1` was set for the platform arm on both machines (on linuxmini with the extracted `libmsquic` 2.6.4 on `LD_LIBRARY_PATH`). `TITANIUM_MANAGED_AESGCM`, `TITANIUM_UDP_OFFLOAD` and `TITANIUM_SOAK_SECONDS` were unset, so the managed arm carries the shipped default on each OS (managed AES-GCM on Linux, the platform cipher on Windows), and every socket is a loopback ephemeral port. `TlsBenchmarkConfig` is unchanged (1 warm-up, 10 iterations, `InvocationCount=1`, `UnrollFactor=1`, `LaunchCount=1`) and so are `WarmupCount` and `IterationCount`. The one benchmark change is the fairness fix: the TLS bulk cell moves 256 MiB per invocation and the old QUIC bulk cell moved 64 KiB, so the same config amortised a one-off first-wake cost to nothing for TLS and charged it in full to QUIC. `Bulk64KiB` now runs 16 back-to-back transfers through `QuicBenchHarness.TransferRepeated` with `OperationsPerInvoke = 16`, so BenchmarkDotNet divides by 16 and the cell still reports time per 64 KiB transfer, every measured transfer exactly `RepeatedBulkBytes`. No product code changed. A ratio in this section is the platform time divided by the managed time, so above 1.00 means managed is faster; the bar for bulk is 0.98.

What percentiles exist. This config reports Mean, Error, StdDev, Median and P95, plus MemoryDiagnoser's Allocated. The Median is the 50th percentile, so p50 and Median are the same number; there is no other percentile and none is invented here.

**Bulk 64 KiB, fixed shape, per transfer** (median of the three launches for each column; "mean" is the median of the three run means):

| OS | Arm | Mean (µs) | Median = p50 (µs) | p95 (µs) | Allocated per transfer | Ratio at the median |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Windows | Platform | 231.8 | 232.6 | 242.5 | 67,910 B | |
| Windows | Managed | 568.5 | 570.1 | 598.7 | 66,442 B | **0.408** |
| linuxmini | Platform | 155.5 | 160.8 | 190.8 | 67,190 B | |
| linuxmini | Managed | 209.9 | 208.7 | 257.3 | 66,616 B | **0.770** |

Run medians in launch order, µs. Windows platform 267.2, 232.6, 231.0 and managed 570.1, 575.3, 552.2, per-launch ratios 0.469, 0.404, 0.418. linuxmini platform 156.3, 160.8, 183.1 and managed 187.4, 208.7, 235.0, per-launch ratios 0.834, 0.770, 0.779. Ratio of the means is 0.408 on Windows and 0.741 on linuxmini. The linuxmini managed arm is the loose one: launch 3 has a mean of 289.0 µs against a median of 235.0 µs and a p95 of 490.3 µs, so the median is the figure to read. Allocation per transfer is managed bytes on the benchmark thread, about 64 KB of which on both arms is the harness's own 65,536-byte read buffer; managed is at or below the platform arm on both OSes (66,442 against 67,910 B on Windows, 66,616 against 67,190 B on linuxmini), so allocation parity holds on this cell on both.

**Handshake and 100-byte, unchanged shape, same launches** (median of the three run medians):

| OS | Cell | Platform | Managed | Ratio | Bar | Verdict |
| --- | --- | ---: | ---: | ---: | --- | --- |
| Windows | Handshake (5 per invocation) | 5.096 ms | 2.711 ms | **1.880** | at least 1.00 | pass |
| Windows | 100-byte (50 per invocation) | 65.34 µs | 53.17 µs | **1.229** | at least 1.00 | pass |
| linuxmini | Handshake (5 per invocation) | 2.302 ms | 1.183 ms | **1.946** | at least 1.00 | pass |
| linuxmini | 100-byte (50 per invocation) | 52.35 µs | 29.44 µs | **1.778** | at least 1.00 | pass |

Allocated per operation, platform then managed: Windows handshake 108,282 and 180,392 B, 100-byte 66,608 and 66,158 B; linuxmini handshake 110,589 and 169,594 B, 100-byte 66,635 and 66,139 B. Handshake allocates more on the managed arm on both OSes (it is not a gate here). Per-launch handshake ratios are 1.880, 1.936, 1.774 on Windows and 1.890, 1.995, 1.861 on linuxmini; per-launch 100-byte ratios are 1.150, 1.316, 1.200 on Windows and 2.131, 1.701, 1.877 on linuxmini.

**Old-shape reference, recorded for comparison only, not re-measured, and not comparable with the table above.** This is the original instrument, one cold 64 KiB transfer per invocation, and it no longer exists in the tree. Windows: platform 348.3 µs against managed 839.9 µs, ratio **0.415**. linuxmini: official Tier 2 at `3fa337697` (above), platform 160.4 µs against managed 245.7 µs, ratio **0.653**. A single-run Windows experiment earlier in this phase also read 0.452 for the fixed shape (platform 245.4 µs mean, managed 543.1 µs mean); it is one run and is superseded by the three-launch figure here.

**What the fixed cell says the real gap is.** On Windows the gap is real and about the size the old cell showed: 0.408 against 0.415, managed 570.1 µs against platform 232.6 µs per 64 KiB, about 2.45 times the platform's time, from a managed side that is stable (552 to 575 µs) and a platform side that is stable after its first launch. Amortising the first wake did not narrow it, because it was shared: the platform fell from the 348.3 µs old-shape record to 232.6 µs and the managed from 839.9 to 570.1 µs, both about 30 percent. So on Windows the cold start was never the reason for the bulk shortfall, which is a per-datagram throughput deficit on a warm connection, and the next question there is the send path. On linuxmini the gap is smaller than the old cell showed and it **did move versus 0.653**: 0.770 at the median of the run medians (0.741 on the means) against the official 0.653, up 0.117, or 18 percent of ratio. The whole movement is on the managed side: managed fell from 245.7 to 208.7 µs (-37.0 µs, -15 percent) while the platform did not move (160.4 to 160.8 µs). So on Linux the cold start was a managed-only cost of about 37 µs per transfer and the platform paid essentially none, which differs from Windows, where both arms paid it. The linuxmini bulk cell still does not meet the 0.98 bar: managed is 1.30 times the platform's time per transfer, a gap of about 48 µs, and the fixed ratio sits close to the 0.803 the warm `quic-loop` probe read, as it should now that the cell is warm. One caveat on the comparison with 0.653: the old figure is from `3fa337697` and the only QUIC product change between that commit and `dbf4ffcc1` is `478c97f54` (a receive-registration fix), and the old shape cannot be re-run, so the 0.653 to 0.770 move is the fairness fix plus that one commit, not the fix alone. With a bar of 0.98, both bulk cells still fail on both operating systems; the handshake and 100-byte cells pass with room on both.

### Phase F2: the Windows send offload under the fair cell

Measurement only. No product code, no `TlsBenchmarkConfig`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` change. Question: the Windows send offload (candidate 3: `UDP_SEND_MSG_SIZE` through `SetRawSocketOption`, plus a non-blocking synchronous `SendTo` with `SendToAsync` on `WouldBlock`) was kept when the bulk cell was one cold transfer per invocation and could not show a per-transfer gain. Does it move the fixed cell?

Method. This PC, tree `abe2b952a`, the apphost `benchmarks\Titanium.Managed.Benchmarks\bin\Release\net10.0\Titanium.Managed.Benchmarks.exe` (both inbound UDP allow rules present and enabled, no firewall prompt). `--filter "*QuicBulk*"`, managed arm only (`TITANIUM_QUIC_PLATFORM_LISTENER` unset, so the platform arm is not in the run), the fixed bulk cell (16 back-to-back 64 KiB transfers, reported per transfer). Three separate BenchmarkDotNet launches per arm, alternated on, off, on, off, on, off: `TITANIUM_UDP_OFFLOAD=1` (offload on, the default) against `TITANIUM_UDP_OFFLOAD=0` (portable path). `TITANIUM_MANAGED_AESGCM` and `TITANIUM_SOAK_SECONDS` unset, so the managed arm carries the shipped default (the platform cipher on Windows). Loopback ephemeral ports only. The pairing is launch 1 with launch 2, 3 with 4, 5 with 6. The interval is a Student-t 95% interval on the three paired differences (t = 4.303 for 2 degrees of freedom), which is wide on purpose: three launches is what the instrument has.

**Per transfer, per launch** (µs, managed arm, the offload on and off):

| Launch | Arm | Mean | Median | p95 | StdDev | Allocated per transfer |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 1 | on | 759.3 | 764.7 | 818.0 | 41.9 | 66,584 B |
| 2 | off | 806.5 | 806.0 | 897.7 | 62.8 | 75,977 B |
| 3 | on | 794.1 | 796.6 | 817.3 | 18.8 | 66,384 B |
| 4 | off | 824.0 | 835.3 | 858.1 | 33.9 | 77,348 B |
| 5 | on | 739.3 | 744.7 | 757.7 | 17.9 | 66,626 B |
| 6 | off | 737.8 | 745.7 | 839.2 | 70.6 | 76,928 B |

**Per arm, over the three launches** (µs per 64 KiB transfer):

| Arm | Mean of the run means | Median of the run means | Mean of the run medians | Median of the run medians | Across-launch StdDev of the run means | Range of the run means | Allocated per transfer (median of 3) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Offload on (default) | 764.2 | 759.3 | 768.7 | 764.7 | 27.7 | 739.3 to 794.1 | **66,584 B** |
| Offload off (portable) | 789.4 | 806.5 | 795.7 | 806.0 | 45.6 | 737.8 to 824.0 | **76,928 B** |

**Paired difference, off minus on** (a positive number means the offload is faster):

| On what | Per-pair differences | Mean difference | 95% interval |
| --- | --- | ---: | --- |
| Run means | +47.2, +29.9, -1.5 | **+25.2 µs** (3.2% of the on arm) | [-36.1, +86.5] |
| Run medians | +41.3, +38.7, +1.0 | **+27.0 µs** (3.5%) | [-29.0, +83.0] |

The interval contains zero on both readings, and the point estimate (25 to 27 µs) is smaller than the spread of a single arm across its own three launches (a 55 µs range for the on arm, 87 µs for the off arm, with launch 5 against launch 6 coming out level). **On the fixed cell the offload does not move the per-transfer time beyond the run-to-run spread.** Allocation is the one thing that does move, and it moves far outside the spread: the offload arm allocates about 10.3 KB less per transfer (66,584 against 76,928 B, -13.4%), and every on launch is below every off launch. That is the synchronous send not building a `SendToAsync` operation and its socket address per datagram; it is a real saving and it did not show up as time.

Two cautions on the absolute level. The managed arm read 764.7 µs here against 570.1 µs in the F1 record on this PC; the platform arm was not run in this unit, so no ratio is formed from these numbers, and an absolute time from this session must not be set against one from F1's session. The within-session on against off comparison is the only thing this section claims. Within it the launch-to-launch drift (the on arm fell from 794 to 739 across launches 3 and 5, the off arm from 824 to 738 across launches 4 and 6) is about the size of the effect, which is why the interval is as wide as it is.

**What the offload covers: `sendto` per transfer.** `probe quic-loop managed bulk 8 200` (eight seconds after 200 warm-up operations, one 64 KiB transfer per operation, managed arm, `QuicPathCounters` on), three runs per arm, alternated, counters per transfer:

| Arm | Send calls per transfer (`send-syscalls`) | Datagrams sent per transfer | Datagrams per send call | us per transfer | All-thread bytes per transfer |
| --- | ---: | ---: | ---: | ---: | ---: |
| Offload on | **40.4**, 40.4, 40.4 | 96.4 | 2.39 | 511.9, 510.3, 504.1 | 66,502 to 66,537 |
| Offload off | **101.7**, 101.7, 101.3 | 101.3 to 101.7 | 1.00 | 604.2, 611.5, 617.1 | 73,446 to 74,051 |

So the offload does cut the send calls: 101.7 down to 40.4 per 64 KiB transfer (-60%), because it hands the kernel several datagrams in one call (2.39 per call) where the portable path makes one call per datagram. The datagram count itself is the same to within 5% (96.4 against 101.7; the off arm also receives 67.1 listener datagrams per transfer against 64.1, a few more ACK-only datagrams). The same counters show the rest of the per-transfer shape is unchanged by the offload: 32 to 35 client datagrams and client wakes, 128 to 136 reader notifies, 58 to 60 reader wake-ups and 84 to 88 thread-pool items per transfer on both arms. The offload changes the number of send calls and the allocation per datagram, and nothing else in the per-transfer shape.

**A disagreement that is recorded and not resolved here.** The probe, one transfer at a time and eight seconds long, reads the offload about 100 µs per transfer faster (510 against 611 µs, 17%, all three pairs the same direction), where the fixed BenchmarkDotNet cell reads 25 to 27 µs inside an interval that contains zero. The probe is not the cell: it runs one transfer per operation rather than 16 back-to-back, it is one unmeasured-spread process per run, and its absolute numbers (about 510 µs) are not the cell's (about 765 µs). The decision below is taken on the cell, as the brief says, and the probe is recorded so the discrepancy is visible and nobody reads the 17% as the cell's result. It is not used to propose anything.

**Is the 2.45x in the send path?** The F1 gap on this PC is managed 570.1 µs against platform 232.6 µs per transfer, 337 µs. The offload, with its 61 fewer send calls per transfer, moves the cell by at most 25 to 27 µs by the cell (about 7 to 8% of that gap) and by about 100 µs on the probe (about 30%); on either reading the managed arm with the offload on, the shipped default, is still more than twice the platform arm's time. The offload is therefore not where the 2.45x lives, and removing the remaining send calls cannot close it: with the offload on there are still 40.4 send calls and 96.4 datagrams per transfer. Which per-datagram cost the rest is, is F3's question.

**Decision.**
- **The Windows send path is NOT solved.** The offload does not move the fixed cell beyond the run-to-run spread (paired difference +25.2 µs, 95% interval [-36.1, +86.5] on the run means; +27.0 µs, [-29.0, +83.0] on the run medians), and the managed arm with it on is still more than twice the platform's per-transfer time (the F1 ratio of 0.408 is the last same-session pair; this unit did not re-run the platform arm). It stays on by default because it is already kept, it cuts send calls by 60% and allocation by 13%, and removing it would not help; but it is not to be counted as a fix for the Windows bulk gap, and the earlier wording that treated candidate 3 as the Windows send solution is withdrawn.
- No new send-path candidate is proposed on the strength of this. The offload code was not changed.
- The Windows fixed-cell number with the offload on (the shipped default) in this session is **764.7 µs median, 764.2 µs mean** per transfer, managed arm, allocating 66,584 B per transfer. The F1 ratio of 0.408 is unchanged because no platform arm was run here.
- F3 was not started.

### Phase F3: where the managed bulk time goes

Question: on the fixed Bulk64KiB cell (16 back-to-back 64 KiB transfers, per transfer), which per-datagram cost does the platform stack not pay, how big is it, and does one cost clear twice the 3% keep bar (about 34 µs on Windows, about 12 µs on Linux)? The withdrawn cold-start conclusion is not reused: every figure below is a warm, repeated-transfer figure.

**Method.**

- **Instrument.** A new probe, `probe quic-cell <managed|platform> <seconds> <warmup> <pause-ms> [gap-ms]`, runs the same `QuicBenchHarness.TransferRepeated` shape as the cell (16 back-to-back 64 KiB transfers) and reports, per transfer: wall time, process CPU split into user and kernel, thread-pool items, allocation, the system-wide UDP datagram counters, and the managed `QuicPathCounters`. The optional gap sleeps between operations without timing it, to stand in for what BenchmarkDotNet does between invocations.
- **Windows.** The CPU profile is `dotnet-trace` with `dotnet-sampled-thread-time`, read as Speedscope events. ETW and `wpr` need elevation and were not available, and this sampler cannot see native `msquic` threads or the kernel. Kernel time on Windows therefore comes from the process kernel-time counter and not from the profile. The sampler also labels some blocked waits as CPU time, so these are excluded by rule and counted: the thread-pool idle and spin loop, the IOCP poller blocked in `GetQueuedCompletionStatusEx`, the finalizer thread idle in `RunFinalizers`, other waits (wait handles, `Sleep`, task waits, the timer thread) and sampler suspension. What is left is called active. Idle is not in any share below.
- **linuxmini.** `perf record -F 997 -e cycles -g` with `DOTNET_PerfMapEnabled=1` and `DOTNET_EnableWriteXorExecute=0`, and `perf stat` for syscall counts, per arm, on a clean worktree of this branch (the shared checkout was not touched). The governor stayed powersave. Samples whose stack contains `sched_yield` or `LowLevelLifoSemaphore::Wait` are excluded as idle and spin. The thread pool also spins inside `libcoreclr` in a loop whose stack is cut at `start_thread` (frame pointers end inside `libcoreclr`), which neither mandated exclusion catches; it is the main reason the managed arm's `libcoreclr` bucket is large, and it is removed in the excess figure below by name, not by guess.
- **Pairing.** Windows machine state drifts by tens of percent across minutes, so only paired runs, alternated within one session, are compared. Loopback ephemeral ports only.

**Windows, side by side** (µs per 64 KiB transfer; probe, three alternated runs each, no gap):

| | Managed, shipped | Managed, with path-MTU search | Platform |
| --- | ---: | ---: | ---: |
| Wall per transfer, mean of 3 | 644.0 | 496.5 | 348.1 |
| Process CPU per transfer (user plus kernel, spin included) | 2,466 | 1,924 | 956 |
| Kernel CPU per transfer | 1,176 | 910 | 500 |
| **Kernel share of process CPU** | **47.7%** | **47.3%** | **52.3%** |
| Datagrams sent per transfer (system-wide counter) | 96.4 | 72.4 | 56.8 |
| of which ACK-only datagrams (managed counter) | 32.1 | 24.1 | not counted |
| Send calls per transfer | 41.0 | 33.4 | not counted |
| Thread-pool items per transfer | 33.9 | 21.3 | 15.6 |
| Wall per datagram | 6.7 | 6.9 | 6.1 |

The datagram counts are from one run each and are stable to a few tenths; the CPU and thread-pool rows of that one run were taken in a noisy minute (managed read 1,139 µs wall) and are not used above. With a 10 ms gap between operations the gaps are the same size: managed shipped 707.1, managed with the search 569.3, platform 395.8 (mean of three), so the idle is shared by both arms and does not change the order or the size of the Windows difference.

Managed profile, active samples only (13.8% of sampled thread time; the rest was 48.2% pool idle and spin, 24.2% other waits, 8.2% IOCP poller blocked, 3.5% finalizer idle, 2.1% sampler suspension). Leaf shares of active time: `UdpSocketTransport.SendAsync` 27.9%, `Monitor.Enter_Slowpath` 20.1% (reached from stream read steps, `AcceptDatagramAsync`, `NotifyStreams`, `RunClientAsync`, `FlushAsync` and `RentAddress`), `SendBatchWindowsAsync` 17.8%, the single-buffer `ReceiveFrom` 11.6%, `BCryptEncrypt` 5.3%, `QuicPacketProtector.Decrypt` 5.2%, `sendto` 3.5%. The send path and the receive call are about 57% of active time, and every one of those frames runs once per datagram or once per send call. Platform managed-thread profile, active samples only (9.1% of sampled thread time): `Monitor.Enter_Slowpath` 40.6%, `Buffer.MemmoveInternal` 35.3%, `QuicStream.HandleStreamEvent` 18.8%; the transport itself is native `msquic` and is not visible to the sampler, which is why the platform arm's kernel share comes from the counter and not from here.

**Windows: the named cost.** The platform stack puts about 56.8 datagrams on the wire per 64 KiB transfer, data and acknowledgements together. The managed arm puts 96.4 on the wire: the path datagram size stays at the 1200-byte minimum, so about 54 packets carry the 64 KiB, and an acknowledgement-only datagram follows every second packet (32.1 per transfer) with no hold across datagrams, because the Windows listener has no batch read (`ReceiveQueued` returns 0) and `CompleteBatchAsync` runs per datagram. The cause of the first part is in the code: `UdpSocketTransport.PathProbeLimit` was Linux-only, so on Windows `QuicConnectionSession.AdvancePathMtu` never raised the datagram size above 1200, even with the send offload on. The per-datagram cost the platform stack does not pay is therefore **a 1200-byte datagram where the platform sends a larger one, with an acknowledgement-only datagram behind every second one of them**, about 39.6 extra datagrams per transfer (96.4 against 56.8).

**Windows: measured share and µs.** Turning the search on for Windows (the change committed with this section) takes the managed arm from 96.4 to 72.4 datagrams per transfer, 24 fewer (-25%), 8 of them acknowledgement-only, and from 644.0 to 496.5 µs wall per transfer in three paired alternating runs (642.8 against 500.3, 650.1 against 497.6, 638.9 against 491.5): **-147.5 µs, -22.9%**. With a 10 ms gap the same pairing reads 707.1 against 569.3, **-137.8 µs, -19.5%**. Against the gap to the platform (644.0 against 348.1, 295.9 µs), the MTU part is **about 50% of the gap, 138 to 148 µs per transfer**. Cross-check on the datagram count: 24 fewer datagrams for 147.5 µs is 6.1 µs per datagram avoided, which is the measured wall per datagram on the platform arm (6.1 µs), as it should be if the cost is per datagram. The remaining 39.6 minus 24 = 15.6 extra datagrams (72.4 against 56.8) at the same 6.1 µs is about 95 µs, or the other 32% of the gap, and about 53 µs of the gap (18%) is neither.

Kernel share, side by side: 47.7% managed against 52.3% platform, so the managed arm is not more kernel-bound; both spend about half their process CPU in the kernel. The cost is in the number of wake-and-send cycles, not in a more expensive cycle: managed wall per datagram (6.7 µs) is within 10% of the platform's (6.1 µs).

**Windows: twice-the-bar statement.** The bar is 3% and twice the bar is 6%, about 34 µs against the 3%-bar figure of the brief on Windows. **One cost clears twice the bar: the 1200-byte datagram size.** Arithmetic: 147.5 µs / 644.0 µs = 22.9% against a bar of 6%, 3.8 times twice the bar; in µs, 147.5 / 34 = 4.3 times the 34 µs bar quoted in the brief (138 / 34 = 4.1 on the gapped pairing). The change is a one-line widening of `PathProbeLimit` to include the Windows send offload; it is kept under the normal rule (below).

**Windows: what is not claimed.** The acknowledgement-per-two-packets part is larger still when probed: raising both ACK thresholds from 2 to 4 on top of the MTU change took a further 120 µs out of the transfer in the same pairing. It is not implemented here. Changing the acknowledgement policy is a protocol-timing change (loss recovery, RTT samples, the peer's ACK-clocked congestion window) and, on Windows, it is a consequence of a receive loop that cannot see more than one datagram at a time; both belong to the receive-path redesign (F5 input), not to a one-line change. The platform datagram size on Windows is inferred from its datagram count and cannot be read from this sampler. No claim is made about native `msquic` internals.

**Keep rule on the MTU change.** Product commit `6298e5280`: `Titanium.Quic.Tests` Release with `TestCategory!=Slow&TestCategory!=Perf`, 239 passed, 0 failed, with `TITANIUM_UDP_OFFLOAD` unset and again with it at `0`; the Linux wire test that checks the datagram size reaches the cap now runs wherever the path search is on, which includes Windows. The Windows target is the fixed bulk cell, which dropped 22.9% (bar 3%). The Linux code path is unchanged by this commit (the expression is `(Linux with the offload on) or (Windows send offload on)`), so the linuxmini Tier-1 comparison is a noise check, not a gain claim: `probe quic-loop managed bulk 5`, `small 5` and `probe quic-handshake managed 5`, five alternating runs of 5 s, previous build against this commit. Bulk per run, µs: previous 155.4, 139.2, 147.6, 139.1, 139.1 (mean 144.1); this commit 137.7, 150.9, 149.0, 144.2, 152.4 (mean 146.8, +1.9%, with the two arms' ranges overlapping, as they must for identical Linux code). 100-byte: 23.5, 23.8, 23.7, 23.6, 23.6 against 23.7, 23.8, 23.7, 23.9, 23.5 (within 1%). Handshake mean 1,028 against 1,035 µs (+0.7%, within 1%). Nothing on Linux moved, which is the expected result, and the Linux bulk "+1.9%" is the run-to-run spread of that cell (the previous build alone ranges 139.1 to 155.4).

**linuxmini, side by side** (µs per 64 KiB transfer; `perf record`, active samples only, idle and spin excluded):

| | Managed | Platform |
| --- | ---: | ---: |
| Wall per transfer, probe, no gap, mean of 3 | 145.5 | 132.6 |
| Wall per transfer, probe, 10 ms gap, mean of 3 | 212.8 | 188.9 |
| Active CPU per transfer | 534.5 | 346.3 |
| Kernel per transfer | 136.6 | 134.0 |
| **Kernel share of active CPU** | **25.6%** | **38.7%** |
| `libcoreclr` per transfer (spin included) | 231.9 | 66.3 |
| Managed Titanium and .NET library code | 129.1 | 10.8 |
| `libcrypto` | 0.1 | 27.9 |
| `libmsquic` | not applicable | 29.9 |
| libc and other native | 16.0 | 48.8 |

The wire shape is the same on both arms on Linux (sends are batched, datagram size reaches the cap), and the kernel time is equal to within 2%, 136.6 against 134.0 µs: the kernel does the same work for both. By syscall the managed arm spends `sendmmsg` 46.3, `epoll_wait` 25.2, `sendmsg` 23.1, `recvmmsg` 11.4 and `recvmsg` 10.1 µs; the platform arm `sendmsg` 73.7, `epoll_wait` 23.8, `recvmmsg` 19.5 µs.

**Linux: the named cost.** The cost the platform stack does not pay on Linux is the managed protocol work done in the managed process: about 129 µs per transfer of Titanium and .NET library code against about 11 µs on the platform arm, of which the managed AES-GCM is about 40 µs against 28 µs for the platform's `libcrypto`. It is spread over packet building, frame parsing, acknowledgement tracking, stream bookkeeping and dispatch, with no single frame large enough to be a candidate. After removing the `libcoreclr` thread-pool spin that the stack cut hides, the managed arm's active CPU is about 64 µs per transfer above the platform's, but it is the CPU of several threads and not wall time: the wall difference on the same cell is 13 µs without a gap (145.5 against 132.6, three runs each) and 24 µs with a 10 ms gap (212.8 against 188.9), against 31 µs in the BenchmarkDotNet cell (the cell's 76 µs managed and 45 µs platform excess over the hot-loop probe is not explained by this section: idle between invocations and the powersave frequency are suspected, and the gap experiment above reproduces most of it for both arms, 67 µs managed and 56 µs platform).

**Linux: twice-the-bar statement.** The bar is about 12 µs and twice the bar about 24 µs of wall. **No single cost has been shown to clear twice the bar on Linux.** Arithmetic: the whole managed-over-platform wall difference is 13 µs (hot loop) to 24 µs (with the gap) to 31 µs (the cell), so at most one cost the size of that entire difference could reach 24 µs, and the measured parts are all smaller: the largest named part, the managed AES-GCM against `libcrypto`, is 40 - 28 = 12 µs of CPU spread across threads and not wall, exactly the 12 µs bar and half of twice the bar, and it is a cipher-implementation choice and not a per-datagram cost that the platform skips. No Linux candidate is proposed.

**Decision.**

- Windows: named cost is the 1200-byte datagram plus the acknowledgement-only datagram behind every second packet, 96.4 against 56.8 datagrams per transfer. The datagram-size part is 147.5 µs per transfer (22.9%), 4.3 times the 34 µs bar, and is implemented and kept as its own commit. The acknowledgement part, about 120 µs on top in a paired experiment, is recorded as an input to F5 and is not implemented.
- Linux: no single cost clears twice the bar; nothing is proposed.
- Not done: F4. No pull request, no merge, no Inspector default change, no change to `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke`.
- Limits: no ETW on Windows, so native `msquic` threads and the kernel are invisible to the sampler; the platform datagram size is inferred; Windows machine state drifts, so only paired alternating runs are claimed; the Linux probe-against-cell gap is described and not explained.

### Phase F4: connection churn

Benchmark only. No product code, no `TlsBenchmarkConfig`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` change, and the bulk cell is untouched. Question: the shape a proxy runs is one new connection after another, and many at once, against a listener that already exists. No cell covered it. How does managed connection setup compare with the platform stack there, in connections per second and in setup latency p50 and p99?

**Answer in one paragraph.** Sequential churn is a managed win: 1.73x the platform's connections per second on linuxmini and 2.84x on Windows, with the setup p99 at or below the platform's (1.09x and 1.40x). **Concurrent churn at 64 in flight is a managed failure, not a slow result: 6 to 10 percent of the connection attempts never complete, each one costs the 10-second handshake limit, the setup p99 is about 10 seconds (the platform's is 22 ms on linuxmini and 69 ms on Windows), and the managed arm completes 9 connections per second on linuxmini against the platform's 711 and 23 against 1,566 on Windows.** By the plan's decision rule, managed connection setup is worse under churn, and **connection churn at 64 in flight now outranks bulk as the top QUIC gap**. The failure begins between 32 and 48 in flight on both operating systems; at 32 and below it does not occur.

**The cell.** `QuicChurnBenchmarks` in `QuicChurnBenchmarks.cs`, `[Config(typeof(TlsBenchmarkConfig))]` like every other QUIC cell, two benchmark methods, each run for `Stack` managed and, with `TITANIUM_QUIC_PLATFORM_LISTENER=1`, platform:

- `Sequential200`: 200 connections opened and closed back to back, one at a time, `OperationsPerInvoke = 200`.
- `Concurrent64`: 64 workers, each opening and closing 4 connections in turn, so 256 connections per invocation with 64 in flight until the last round drains, `OperationsPerInvoke = 256`.
- One listener per stack, created in `GlobalSetup` and reused for the whole cell, with an accept loop that runs for the life of the cell. The server accepts each connection and its first stream, reads one byte, echoes it, then holds the connection open until the client closes.

**What is inside and outside the timing.** Setup latency, per connection: `ConnectAsync` (a real handshake against the existing listener), opening a bidirectional stream, writing one byte, the server accepting the connection and the stream and reading the byte, and the echo arriving back at the client. It is a real handshake plus a stream open, and it is measured per connection with a `Stopwatch`. Outside the setup latency: building the client options (done before the timer starts, a fresh options object per connection), the client `CloseAsync` and `DisposeAsync`, and the server teardown. Connections per second is wall time per invocation, so it additionally includes the client close and waiting until the server has finished with every connection of the invocation; that is why the platform's sequential connections per second on Windows (140) is far below what its setup latency alone implies (3.3 ms p50 would be about 300): its close and teardown cost roughly 4 ms per connection and is inside the rate and outside the latency. Outside both, in `GlobalSetup`: creating the certificate, binding the listener and one smoke connection, whose latency is discarded. So the cell measures connection setup and not listener startup. Both stacks close the same way: the client sends `CLOSE` with error code 0 before disposing. That was not optional: on the managed stack `DisposeAsync` alone sends no `CONNECTION_CLOSE`, so the first version of the cell, which only disposed, left every server-side connection waiting for its own 30-second budget.

**What was added for the percentiles, and where.** BenchmarkDotNet's `StatisticColumn.P95` and `StatisticColumn.Percentile` are percentiles of the iteration measurements, and here one iteration is one invocation, reported as the mean over 200 or 256 connections. With `IterationCount=10` they would be percentiles of ten batch means, which cannot answer a p99 question about connections. So the per-connection latencies are recorded by the cell and printed by columns added to this cell only:

- `ChurnColumnsAttribute` (in `QuicChurnBenchmarks.cs`), an attribute implementing BenchmarkDotNet's `IConfigSource`, placed on `QuicChurnBenchmarks` only. BenchmarkDotNet merges it with the class's `[Config(typeof(TlsBenchmarkConfig))]`; `TlsBenchmarkConfig` is unchanged and no other cell shows the columns.
- Six columns, one `ChurnColumn : IColumn` each: `Setup p50 (us)`, `Setup p99 (us)` (nearest rank over every measured connection attempt), `Conn/s` (completed connections divided by the summed wall time of the measured invocations), `Failed`, `Attempts`, and `Server errors` (failures the server side counted over the whole process, warm-up included; it undercounts, because the listener only hands a failed handshake to an accept call that is waiting).
- The benchmark process writes one text file per stack and sub-case (`TITANIUM_CHURN_DIR`, default the temp directory under `titanium-churn`) and the columns read it in the BenchmarkDotNet host. The columns keep only the invocations BenchmarkDotNet itself marks `Actual`, and refuse to print a number if a recorded wall time differs from BenchmarkDotNet's own measurement of that invocation by more than 2 percent plus 3 ms. BenchmarkDotNet does not list the jitting call among its measurements, so the match is taken at the best start offset, and the benchmark's last, extra allocation-measurement call is never matched.
- A connection that does not complete stays in the sample set at the time it took to fail, so it lands in the tail, and is counted in `Failed`. `Conn/s` counts completed connections only. Nothing is dropped.
- The stock `Mean`, `Median` and `P95` columns are unchanged; they are per connection, from the per-invocation time, so `Mean` for the sequential case is the wall time per connection including close.

Also in the benchmark project only: four `private` to `internal` changes in `QuicBenchHarness.cs` (`Protocol`, `ServerOptions`, `ClientOptions`, `RequireEphemeral`, no behaviour change), and a new probe, `probe quic-churn [managed|platform] [in-flight] [rounds] [repeats]`, that runs the same connection loop without BenchmarkDotNet so the in-flight count can be varied.

**Method.** Tree: the cell is commit `e2cc5112d`. linuxmini (Ubuntu 26.04.1 LTS, kernel `7.0.0-44-generic`, Ryzen 5 7640HS, .NET 10.0.15 on SDK 10.0.404) ran in a separate clean detached worktree at `e2cc5112d`, built with `$HOME/.dotnet/dotnet` and measured with `$HOME/.dotnet` on `PATH` and in `DOTNET_ROOT`, `libmsquic` 2.6.4 on `LD_LIBRARY_PATH`, governor `powersave` before and after every launch, `perf_event_paranoid` -1 and unchanged; the worktree was removed afterwards and the shared checkout was not touched. Windows (this PC, Windows 11 build `26300.10075`, same CPU model) ran the apphost `benchmarks\Titanium.Managed.Benchmarks\bin\Release\net10.0\Titanium.Managed.Benchmarks.exe` built from the branch head `c67cd86ab`, which carries the cell and, from another unit, the 1-RTT acknowledgement experiment that is off by default; no firewall rule was touched and no prompt was clicked. Three separate BenchmarkDotNet launches per OS of `--filter "*QuicChurn*"`, Release, linuxmini first and then Windows. `TITANIUM_QUIC_PLATFORM_LISTENER=1` for the platform arm on both; `TITANIUM_MANAGED_AESGCM`, `TITANIUM_UDP_OFFLOAD` and `TITANIUM_SOAK_SECONDS` unset, so the managed arm carries the shipped defaults. `TlsBenchmarkConfig` is unchanged: 1 warm-up, 10 iterations, `InvocationCount=1`, `UnrollFactor=1`, `LaunchCount=1`. Every socket is a loopback ephemeral port. Each launch is 10 measured invocations, so 2,000 attempts per sequential cell and 2,560 per concurrent cell per launch. Every figure below is the median of the three launch values. Ratios are platform over managed for the two latency metrics and managed over platform for connections per second, so a ratio above 1.00 always means managed is better.

**linuxmini, three launches** (connections per second; setup p50 and p99 in µs; failed attempts out of 2,560 on the concurrent cell, none out of 2,000 on the sequential cell on either arm):

| Cell | Arm | Launch 1 | Launch 2 | Launch 3 | **Median** |
| --- | --- | --- | --- | --- | ---: |
| Sequential, conn/s | Platform | 508 | 476 | 545 | **508** |
| Sequential, conn/s | Managed | 822 | 879 | 879 | **879** |
| Sequential, setup p50 | Platform | 1,012.0 | 881.6 | 891.3 | **891.3** |
| Sequential, setup p50 | Managed | 1,136.4 | 1,062.5 | 1,063.7 | **1,063.7** |
| Sequential, setup p99 | Platform | 3,662.6 | 1,844.4 | 1,792.3 | **1,844.4** |
| Sequential, setup p99 | Managed | 1,780.5 | 1,683.2 | 1,698.3 | **1,698.3** |
| Concurrent 64, conn/s | Platform | 711 | 559 | 964 | **711** |
| Concurrent 64, conn/s | Managed | 11 | 9 | 9 | **9** |
| Concurrent 64, setup p50 | Platform | 8,330.6 | 7,463.2 | 8,143.5 | **8,143.5** |
| Concurrent 64, setup p50 | Managed | 15,864.6 | 15,669.9 | 15,540.1 | **15,669.9** |
| Concurrent 64, setup p99 | Platform | 21,881.7 | 1,000,889.1 | 20,302.5 | **21,881.7** |
| Concurrent 64, setup p99 | Managed | 10,176,104.4 | 10,681,283.5 | 13,510,212.1 | **10,681,283.5** |
| Concurrent 64, failed | Platform | 0 | 0 | 0 | **0** |
| Concurrent 64, failed | Managed | 167 | 151 | 144 | **151 (5.9%)** |

**Windows, three launches** (same units; no failures on the platform arm or on the managed sequential cell):

| Cell | Arm | Launch 1 | Launch 2 | Launch 3 | **Median** |
| --- | --- | --- | --- | --- | ---: |
| Sequential, conn/s | Platform | 139 | 140 | 145 | **140** |
| Sequential, conn/s | Managed | 396 | 398 | 404 | **398** |
| Sequential, setup p50 | Platform | 3,261.3 | 3,306.0 | 3,357.2 | **3,306.0** |
| Sequential, setup p50 | Managed | 2,264.6 | 2,323.0 | 2,249.2 | **2,264.6** |
| Sequential, setup p99 | Platform | 5,239.4 | 5,209.4 | 5,131.1 | **5,209.4** |
| Sequential, setup p99 | Managed | 3,755.8 | 3,710.9 | 3,368.3 | **3,710.9** |
| Concurrent 64, conn/s | Platform | 1,566 | 1,511 | 1,576 | **1,566** |
| Concurrent 64, conn/s | Managed | 22 | 23 | 23 | **23** |
| Concurrent 64, setup p50 | Platform | 20,242.4 | 18,837.8 | 18,974.5 | **18,974.5** |
| Concurrent 64, setup p50 | Managed | 28,041.6 | 21,731.4 | 19,241.1 | **21,731.4** |
| Concurrent 64, setup p99 | Platform | 61,856.2 | 68,929.0 | 73,299.4 | **68,929.0** |
| Concurrent 64, setup p99 | Managed | 10,078,436.8 | 10,197,720.1 | 10,176,183.8 | **10,176,183.8** |
| Concurrent 64, failed | Platform | 0 | 0 | 0 | **0** |
| Concurrent 64, failed | Managed | 347 | 208 | 247 | **247 (9.6%)** |

**The ratios, and both p99s** (median of three launches; both arms' setup p99 in the two right columns):

| OS | Sub-case | Conn/s ratio (managed / platform) | p50 ratio (platform / managed) | p99 ratio (platform / managed) | Platform p99 | Managed p99 |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| linuxmini | Sequential 200 | **1.73** | 0.84 | 1.09 | 1.84 ms | 1.70 ms |
| linuxmini | Concurrent 64 | **0.013** | 0.52 | **0.002** | 21.9 ms | **10.68 s** |
| Windows | Sequential 200 | **2.84** | 1.46 | 1.40 | 5.21 ms | 3.71 ms |
| Windows | Concurrent 64 | **0.015** | 0.87 | **0.007** | 68.9 ms | **10.18 s** |

**What each row says.**

- **Sequential, managed is ahead.** Connections per second 1.73x (linuxmini) and 2.84x (Windows). The p99 is at or below the platform's on both. The one number that goes the other way is the linuxmini p50: managed 1,063.7 µs against 891.3 µs, the platform's setup is 16 percent faster at the median there (ratio 0.84), and managed wins the rate and the tail anyway because the platform's close and teardown are much more expensive (inside the rate, outside the latency). The platform's linuxmini sequential p99 in launch 1 (3,662.6) is a single noisy launch; launches 2 and 3 are 1,844.4 and 1,792.3.
- **Concurrent, managed does not survive 64 in flight.** The managed arm completed 2,409 of 2,560 attempts on linuxmini (median launch) and 2,313 of 2,560 on Windows; the rest ended after about 10 seconds. The first failure recorded in every launch has the same shape, and the failure counts and the roughly 10-second failure time match it: the client's `ConnectAsync` returned, and then the echo read returned end-of-stream when the server gave up on the handshake at its 10-second limit and closed the connection (`QuicException: The handshake timed out` from the listener's accept). Only the first failure message per launch is kept, so the claim is for that one and for the failure times, not for each of the several hundred. The platform arm had zero failures in all 6 launches. The managed p50 over all attempts on Windows (21.7 ms) is close to the platform's (19.0 ms) and on linuxmini 15.7 against 8.1 ms (0.52); the problem is the tail and the failures, not the median. `Conn/s` is low because each invocation cannot finish before the failed attempts time out, so a launch is 10 to 30 seconds per invocation. Platform outliers exist as well and are recorded: its linuxmini concurrent p99 in launch 2 is 1,000,889 µs (about one second), against 21,882 and 20,303 in the other two launches, and its linuxmini concurrent rate ranges 559 to 964.
- **Where it starts.** `probe quic-churn managed <n> 4 3`, three repeats of n x 4 connections, one listener, same loop as the cell. linuxmini: 16 in flight, 0 failed of 64, 2,084 to 2,536 conn/s, p99 8.8 to 11.8 ms; 32: 0 failed of 128, 2,111 to 2,612 conn/s, p99 13.9 to 21.0 ms; 48: failures in 2 of 3 repeats (8 and 5 of 192, p99 17.6 and 10.3 s); 56 and 64: failures in every repeat. Windows: 16, 32 and 40 in flight: 0 failed in all repeats (about 1,000 conn/s, p99 19 to 49 ms); 48: 2 to 4 failed of 192 in every repeat (p99 about 10.3 s); 64: 21, 25 and 40 failed of 256. The platform arm at 64 in flight with the same probe: 0 failed, 1,250 to 2,851 conn/s on linuxmini (p99 18 to 69 ms) and 1,413 to 1,716 conn/s on Windows (p99 50 to 84 ms). So the managed stack is clean up to roughly 32 to 40 simultaneous handshakes against one listener socket, and not at 48 and above. Below the threshold on Windows the managed stack is not faster either: at 32 in flight it reads about 1,000 conn/s with a p50 of 29 ms against the platform's 1,050 to 1,310 conn/s with a p50 of 9 to 12 ms (probe, one sitting, not the cell).
- **What is not claimed.** The cause is not diagnosed here, because this unit is benchmark-only. What the evidence shows is that the server side never completed a handshake the client believed complete, only when many handshakes arrive at the listener together. That is consistent with a datagram lost in the burst that the client does not recover (the client's last handshake flight), but nothing here proves it, and no packet capture was taken. `netstat -s -p udp` receive errors read 0 before and after a failing run on Windows, which neither supports nor rules out a socket-buffer overflow. The managed stack sets no socket buffer sizes in `src/Titanium.Quic`, a fact and not a finding. The failed-attempt counts are per attempt and per launch and vary (144 to 167 of 2,560 on linuxmini, 208 to 347 on Windows).

**Bulk, for context.** Not re-measured: an official bulk run is expensive and nothing here changes it. The fixed-cell bulk ratios stay as recorded above: Windows 0.408 in F1, before the path-MTU fix `6298e5280` that F3 measured as taking 22.9 percent off the managed time per transfer (the brief for this unit expects about 0.49 now; it was not measured here), and linuxmini 0.770. Both are slower than the platform but complete every transfer.

**Ranking.** The plan's rule: if managed connection setup is worse under churn, that becomes the top QUIC gap and outranks bulk. It is worse under concurrent churn, and by far: 6 to 10 percent of connection attempts fail at 64 in flight, the setup p99 is about 10 seconds against 22 to 69 milliseconds, and the connection rate is 1.3 to 1.5 percent of the platform's. A bulk ratio of 0.41 to 0.77 is a slow transfer; a failed connection is no transfer. **Concurrent connection churn now outranks bulk as the top QUIC gap.** Sequential churn does not: there the managed stack is already above the platform on rate and at or below on p99 on both operating systems, with only the linuxmini p50 (0.84) behind. F5 was not started and this record names no fix.

**Gates.** `Titanium.Quic.Tests` Release with `TestCategory!=Slow&TestCategory!=Perf`: 244 passed, 0 failed, with `TITANIUM_UDP_OFFLOAD` unset and again with it at `0` (the test project builds alongside the benchmark project). `tools/ci/preflight.ps1 -Mode build` passed before the push of `e2cc5112d`. No pull request, no merge, no Inspector default change, no soak variable.

### Phase F5a: the 1-RTT acknowledgement threshold

**Label: measured, fingerprint-visible, not on by default.** This is an experiment that is in the tree and measured. It is not the shipping policy, nothing in the product turns it on, and every managed connection acknowledges every second ack-eliciting 1-RTT packet exactly as before.

Question: on the fixed Bulk64KiB cell (16 back-to-back 64 KiB transfers, per transfer), does acknowledging every fourth in-order ack-eliciting 1-RTT packet instead of every second take the Windows managed time down beyond the run-to-run spread, with no other cell moving? F3 probed this at about 120 µs on top of the path-MTU change and did not implement it, because it is a protocol-timing change that a peer can see.

**The switch, its default, and the gate.** Three commits, in this order, each separately revertable:

1. The experiment. `QuicConnectionCore.AcknowledgeEveryFourthInOrderPacket`, an internal property, **false by default**. With it off the threshold is the constant 2 and every branch is the old one: the delay-origin change and the in-order-run reset described below are both behind the switch, so an off connection reports the same `ack_delay` and takes the same branches as before the change. The existing tests that assert the two-packet threshold (`AFirstPacketIsHeldAndASecondIsAcknowledgedAtOnce` and the rest of `QuicAckDelayTests`) are unchanged and pass with it off; the experiment tests turn it on explicitly.
2. The gate. The decision is on the connection options, next to `AllowManagedStackUnderFips` in `ManagedQuicOptions.cs`: `ManagedQuicClientConnectionOptions` and `ManagedQuicServerConnectionOptions` each carry an internal `AcknowledgeEveryFourthInOrderPacket` (the request) and a public `FingerprintProfile` (the declaration that this connection is meant to look like a browser). `QuicConnectionCore.ConfigureAcknowledgementExperiment(requested, fingerprintProfileConfigured)` is the only writer of the switch (its setter is private) and stores `requested && !fingerprintProfileConfigured`, so **a connection with a fingerprint profile cannot reach the faster threshold**: there is no path that sets both, and it is not a matter of the option being ignored later. Both connect paths call it (`ManagedQuicConnection.ConnectAsync` for the client, the listener's hello completion for the server), and `Http3Client` now forwards the handler's `FingerprintProfile` into the QUIC options. It is not a global static and not an environment variable. `TlsStreamOptions` already carries the `FingerprintProfile` and `AllowManagedStackUnderFips` for TLS streams, but a TLS stream sends no acknowledgements, so the switch has no member there; the QUIC options are where the connection's profile and its acknowledgement policy meet.
3. This record.

The guarantee is a test: `AConnectionWithAFingerprintProfileKeepsTheTwoPacketThresholdEvenWithTheExperimentSwitchOn` sets a profile on the options, turns the switch on, and asserts the switch stays off and the second in-order packet is acknowledged at once, three times over. `OnlyAConnectionWithNoFingerprintProfileCanRunTheExperimentAndOnlyWhenItIsSwitchedOn` runs the four combinations of switch and profile over a loopback connection and checks both ends. With the gate removed (`requested` stored unconditionally) both fail.

**Change (switch on).** `QuicHandshake.AcknowledgeEliciting` and `ReleaseAcknowledgement` compare `_applicationUnacked` with `AckThreshold()` instead of the literal 2. With the switch on, `AckThreshold()` is 4 (`AckEveryPacketsExperiment`) for in-order 1-RTT packets; after an out-of-order or late 1-RTT packet it is 2 until 64 in-order ack-eliciting packets have passed (`AckRunToRestore`), then 4 again. A new connection starts at 4. With the switch off it is always 2 (`AckEveryPackets`). Why the fallback exists is in "Loss recovery" below. On Windows `UdpSocketTransport.ReceiveQueued` returns 0, so there is no batch read, `ReleaseAcknowledgement` runs per datagram, and the old release at two staged an acknowledgement-only datagram behind every second packet. Both comparisons had to move for the gain; moving only the one in `AcknowledgeEliciting` leaves Windows at one acknowledgement per two packets because the hold released at two.

**Preserved behaviours with the switch on, each pinned by a test in `QuicAckDelayTests` (Release).**

| Behaviour | How it was verified |
| --- | --- |
| Out-of-order, Initial and Handshake packets are acknowledged at once | The branch still calls `StageAck(kind)` first and returns; Initial and Handshake never reach the counter, and a 1-RTT packet before the handshake completes takes the same branch. `AnOutOfOrderPacketIsAcknowledgedAtOnce` (unchanged) and `AnOutOfOrderPacketAfterHeldPacketsIsAcknowledgedAtOnceWithADelayOfItsOwn` (three held, then a gap, one acknowledgement at once). The handshake suites (`QuicHandshakeTests`, `QuicInitialTests`, `QuicRetryTests`) are unchanged and pass |
| The 25 ms `MaxAckDelay` deadline fires, from the first unacknowledged packet | `ThreeHeldPacketsAreAcknowledgedWhenTheDelayRunsOutFromTheFirstOne`: packets arrive at 0, 10 and 20 ms, `AckDeadline` and `NextTimeout()` stay at 25 ms, nothing goes out at 24 ms, one acknowledgement covers all three at 25 ms and `BytesInFlight` is 0 |
| `ack_delay` stays truthful and capped | `AckDelayUnits` is unchanged and still capped at `MaxAckDelay`. One stale case exists and a held batch of up to three makes it bigger: an out-of-order packet that raised the largest number was acknowledged with the delay measured from the last in-order packet. With the switch on that branch moves the delay origin to the new largest packet (off, it is the old branch, a batch of at most one). `AnOutOfOrderPacketAfterHeldPacketsIsAcknowledgedAtOnceWithADelayOfItsOwn` checks the client's smoothed RTT after a 40 ms sample: 0 ms reported, not the 20 ms age of the held batch. `TheAckDelayOfAHeldBatchIsTheWaitOfItsLargestPacketAndNeverMoreThanTheCap` checks the 15 ms wait of the largest packet at the deadline. `AnAcknowledgementRidesInTheNextStreamPacket` and `TheAcknowledgementReportsHowLongTheLargestPacketWaited` (unchanged) cover the riding path |
| A hold releases on `ReleaseAcknowledgement` whatever the count | The flag is always cleared. The release stages the acknowledgement once as many packets are pending as the threshold asks (four, or two after a gap); one to three stay pending under the deadline the first one set, which is how the old code treated one pending packet. `AHoldReleasesAtTheThresholdAndKeepsFewerPacketsUnderTheDeadline` checks three held and released (nothing, deadline kept), a fourth held (nothing before the release, one acknowledgement at it), a release with no hold (nothing), and that a closed hold does not stay on |

Reading of the brief's last item: it says a hold releases whatever the count if at least one is pending. Staging at one pending packet would put an acknowledgement behind every datagram on Windows and behind every one-datagram batch on Linux, which is the opposite of the change, and the old code did not do it either (it released at two). So the hold always ends and the staging follows the threshold. If the other reading was meant, that is a one-line change and a different measurement.

**Loss recovery.** `QuicLossRecovery` has no assumption that two is the maximum unreported count. The packet threshold is 3 packets below the largest acknowledged number, the time threshold uses the larger of the latest and smoothed RTT, the RTT sample subtracts the peer's `ack_delay` capped at `MaxAckDelay`, the application-space PTO already adds `MaxAckDelay`, and `QuicNewReno` and `QuicCubic` grow by acknowledged bytes with no per-acknowledgement cap, so a delayed acknowledgement of four packets opens the window by the same bytes as two acknowledgements of two. The one real interaction is the minimum window: after loss, or persistent congestion, the window can be two packets (`MinimumWindow`), and a sender in a window of two or three packets would wait the whole 25 ms for an acknowledgement that the fourth packet never triggers. That is the affected case, and the threshold stays at 2 there: any out-of-order or late 1-RTT packet drops it back to 2, and it returns to 4 after 64 in-order packets (about 77 KB, long past the window growing back past ten packets). `TheThresholdFallsBackToTwoAfterAGapAndComesBackAfterAnInOrderRun` checks both edges. A sender whose packets are all lost sends a probe, and the probe's packet-number jump is a gap, so that case reaches the fallback too.

**Tests.** The experiment adds nine tests and changes none: six that run with the switch on (the four-packet threshold, which is the counterpart of the unchanged two-packet test, the three-held deadline, the hold release, the out-of-order delay, the held-batch delay and the fallback), `TheEveryFourthExperimentIsOffByDefaultAndAConnectionAcknowledgesEverySecondPacket`, and the two gate tests above; 239 became 248.

**Gates (Release, one `dotnet test` at a time, loopback ephemeral ports, `TestCategory!=Slow&TestCategory!=Perf`).** Run on the code as landed (the third commit is documentation only).

| Gate | Result |
| --- | --- |
| `Titanium.Quic.Tests`, switch off (the nine new tests filtered out), `TITANIUM_UDP_OFFLOAD` unset | 239 passed, 0 failed |
| The nine new tests, which turn the switch on themselves | 9 passed |
| `Titanium.Quic.Tests`, everything | 248 passed, 0 failed |
| The same three with `TITANIUM_UDP_OFFLOAD=0` | 239, 9 and 248 passed |
| Loss, retransmission and simulator classes by name (`QuicLossTests`, `QuicLossEdgeTests`, `QuicSimulatorTests`, `QuicCampaignTests`, `QuicCubicComparisonTests`, `QuicNewRenoTests`, `QuicTimerAdvanceTests`, `QuicAckDelayTests`, `QuicConnectionCoreTests`), no category filter, offload unset and at 0 | 48 passed each time |

**Which arms carry a fingerprint, and which do not.** Recorded so a later reader cannot mistake a measured experiment for something that ships.

| Arm | Path | Fingerprint profile | This experiment |
| --- | --- | --- | --- |
| MITM Lite | Browser to origin, intercepted | Possible; an origin may fingerprint us | Cannot reach it: a connection with a profile is held at two by the gate. Chrome-compatible only |
| MITM Full | Browser to origin, intercepted | Possible; an origin may fingerprint us | Cannot reach it, same gate |
| Reverse | Client to our own backend | None (`ManagedTlsOptions()` sets no `FingerprintProfile`; `RejectUpstreamFingerprint` refuses `httpClient.fingerprint` before the managed stack is reached) | Could run it, because the gate allows a connection with no profile, but the switch is internal and off, and nothing in the proxy sets it. Turning it on for reverse connections is a separate decision |

The spacing of acknowledgements is visible to a peer, so the experiment is fingerprint-visible by construction. The QUIC handshake does not yet build its hello from a `FingerprintProfile` (the TLS engine hello does not use it yet either), so `FingerprintProfile` on the QUIC options is the declaration that keeps the policy Chrome-compatible, not a claim that the hello is.

**Measurement.** Clean worktrees, `probe quic-cell managed 8 2 500` on Windows (`5 2 500` on linuxmini), before at `9f6b1b4f8` and after with the switch on, alternated within one session (before first, then after; the order flipped on even pairs on linuxmini). Loopback ephemeral ports only. The datagram counts are the system-wide UDP counters; ACK-only datagrams are the managed counter. The decision figure, on non-overlapping runs, is **401 to 320 µs per bulk transfer (-20%) and 24.1 to 12.0 ACK-only datagrams per transfer**. The table is the record of the three alternating runs of the held commit, which read the same direction and size.

| Per 64 KiB transfer, managed arm | Windows before | Windows after | linuxmini before | linuxmini after |
| --- | ---: | ---: | ---: | ---: |
| Wall, µs, runs 1 to 3 (Windows) or 1 to 5 (linuxmini) | 428.4, 401.5, 446.3 | 325.8, 329.1, 360.5 | 148.6, 146.2, 145.3, 139.8, 142.5 | 139.4, 143.8, 147.2, 145.2, 140.4 |
| **Wall mean** | **425.4** | **338.5 (-86.9 µs, -20.4%)** | **144.5** | **143.2 (-0.9%)** |
| Operation median, µs, mean | 398.7 | 303.0 | 134.6 | 135.1 |
| Operation p95, µs, mean | 565.0 | 514.6 | 198.8 | 195.2 |
| Process CPU, µs, mean | 1,616.1 | 1,290.9 | 870.9 | 852.6 |
| Kernel CPU, µs, mean | 705.1 | 592.6 | 309.0 | 318.1 |
| **Datagrams sent** | **72.5** | **60.3** | **13.98** | **13.80** |
| **ACK-only datagrams** | **24.1** | **12.0** | **5.34** | **5.20** |
| Send calls | 32.4 | 20.3 | 13.52 | 13.38 |

Windows: every one of the three after runs is faster than every before run (the slowest after, 360.5, against the fastest before, 401.5), and the spread of each arm is about 10% (44.8 and 34.7 µs), so the 86.9 µs fall is about two spreads. The 12.1 fewer ACK-only datagrams per transfer match the arithmetic exactly: 48 packets from the listener, one acknowledgement per two before and per four after (24 to 12). At the 6.1 µs per datagram that F3 measured, 12.1 datagrams are about 74 µs of the 86.9 µs. linuxmini is flat: its batch read already holds acknowledgements, so the wire shape moved by 0.18 datagrams and 0.14 ACK-only datagrams per transfer, and the time moved by -0.9%, inside the arms' own spread (139.8 to 148.6 against 139.4 to 147.2); `probe quic-loop managed bulk 5`, five runs, read 145.3 before and 140.7 after (-3.2%, the before arm alone ranges 136.7 to 154.7). Nothing was claimed or expected there.

**Other cells, and the caveats that stay.** linuxmini 100-byte (`probe quic-loop managed small 5`, five runs) 23.76 before, 23.66 after µs (-0.4%); linuxmini handshake (`probe quic-handshake managed 5`, five runs) 1,039.2 before, 1,032.9 after µs (-0.6%). **The Windows 100-byte and handshake cells could not prove 1% by timing, although the wire shape is identical.** They were run as 16 alternating pairs each of 3 to 5 s. The per-operation counters of the 100-byte cell are identical before and after (1.0 listener datagram, 2.0 sent datagrams, 0.0 ACK-only per operation), and the handshake sends the same number of datagrams (13.84 before, 13.83 after, system counter), so the wire work is the same and only the compare in the threshold differs. By time the Windows 100-byte medians are 55.25 before and 56.3 after µs (+1.9%, ranges 45.6 to 110.4 and 47.8 to 66.3). This Windows machine drifts by that much between adjacent runs, so a 1% bar cannot be shown by time on these two cells; it is shown by the identical wire counts. **linuxmini is flat because its batch read already holds acknowledgements**, so the change has nothing to take out there.

**The handshake outlier, and medians.** The Windows handshake read of the after arm was +12% at one point. That read was the pull of one run on the mean: the 5,495 µs handshake, the slowest sample of the after arm and about 1.8 times that arm's median. **It is dropped, and medians are used, for this reason**: a mean over 16 alternating pairs of 3 to 5 s on this machine is moved by a single stall (the before arm has its own at 10,351 µs), the change has no mechanism that could add 2.5 ms to one handshake (the handshake's Initial and Handshake packets, and every 1-RTT packet before the handshake completes, take the unchanged acknowledge-at-once branch, and the datagram count is identical, 13.84 against 13.83). With the outlier dropped the medians read 2,994 µs before and 3,058 µs after (+2.1%) and the means differ by about 0.6%. **So the +12% was an outlier and not a real change. It is not a real regression: the roughly 2% that remains on the medians is within the drift of this machine, the wire shape is unchanged, and nothing here claims the handshake got slower or faster.** The earlier medians quoted for this cell in the held record (3,097 and 3,266 µs, +5.5%) are superseded by these.

Projected effect on the ratios, which were not re-measured against the platform arm in this session. Windows: F3 put managed with the path-MTU search at 496.5 µs against 348.1 µs for the platform (platform over managed 0.70); taking the measured 20% off gives about 395 µs and 0.88, and in this session's own numbers the managed arm (338.5) is at the F3 platform figure (348.1), which is parity within the drift and is not claimed as a ratio. Linux: unchanged, 145.5 to 143.2 µs against 132.6 for the platform (0.911 to 0.926, inside the spread).

**Decision.** Kept, as an experiment that is off by default. The numbers clear the keep rule for the Windows fixed cell (-20%, bar 3%, beyond the arms' own 10% spread) with no cell regressed (linuxmini bulk -0.9%, 100-byte -0.4% and handshake -0.6%, inside the spread; Windows 100-byte and handshake unchanged on the wire and inside the machine's drift). The change is wire-visible, so it is not made the shipping policy: the switch is internal, off, and unreachable for any connection with a fingerprint profile. Making it the policy for any arm is a separate decision for the user, and F5b (a batch read that coalesces acknowledgements while still acknowledging every second packet) remains the admissible change that helps every arm.

### Concurrent churn root cause

Diagnosis of the Phase F4 failure: 64 simultaneous connections to one managed listener, 6 to 10 percent of them never completing and the setup p99 at about 10 seconds. Product code changed, with tests that fail before the change. No pull request, no merge, no Inspector default change, no soak variable, and `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` and `OperationsPerInvoke` are untouched.

**Answer in one paragraph.** Two defects meet. (1) **Trigger: the listener's one UDP socket has the operating system's default receive buffer.** On Windows that is 65,536 bytes (measured, see below), which holds about 48 of the padded 1,200 byte datagrams that a burst of handshakes puts on the socket; the rest are dropped by the operating system, without a counter on Windows and with `UdpRcvbufErrors` on Linux. That is the fixed limit between 40 and 48. (2) **Defect: a managed client never resends a lost Handshake packet once it has taken the server's flight.** `QuicConnectionCore.HandleDatagram` and `HandleTimeout` (and `AcknowledgeApplication`) set `_loss.HandshakeConfirmed = true` as soon as `HandshakeComplete` is true. On a server that is right: completing the handshake means the client's Finished arrived. On a client, `HandshakeComplete` turns true one flight earlier, when the client has taken the server's Finished and staged its own, so the client treated the handshake as confirmed while the server still lacked its Finished. `QuicLossRecovery.OnTimeout` then called `DiscardHandshake()` and `QuicConnectionCore.Retransmit` returned early for Handshake packets, so the client's Finished was dropped from the flight at the first timer and never resent. If the datagram that carries it is one of the dropped ones, the client finishes `ConnectAsync`, writes its byte, and waits; the server sits in `WaitFinished` until `ManagedQuicListener.Expire` closes it at the 10 second handshake limit. Defect (2) is what makes a drop fatal; trigger (1) is why it only happens in a burst. Both are fixed. After the fix 0 of 2,560 attempts fail at 64 in flight on both operating systems.

**The mechanism, in the order it happens.**

1. 64 clients each send a padded 1,200 byte Initial to the listener's single socket. The listener loop (`ManagedQuicListener.RunAsync`) reads one datagram, or a batch of up to `MaxBatch` (32), per wake and answers each; it is not blocked, but a burst can arrive faster than the socket buffer drains.
2. The client takes the server's flight, `HandshakeComplete` becomes true, and the client sends its acknowledgements and the Handshake packet that carries its Finished, each sealed packet as its own datagram (`SealAndStage` stages one packet per datagram), followed by its 1-RTT stream data.
3. Under the burst some of those datagrams meet a full socket buffer and are dropped. The Finished datagram is one of them; the 1-RTT datagrams behind it are not.
4. The server holds a 1-RTT packet that arrives before its handshake is done (`_heldApplication`, up to `HeldApplicationLimit`, 16) and does not acknowledge it, by design; the dumps hold 6 to 9.
5. The client's loss timer for the Handshake space is gone (point (2) above), so nothing resends the Finished. The 1-RTT data is resent by its own timer, held again, and the held packets stay held.
6. At 10 seconds `Expire` closes the server side with `QuicError.ConnectionTimeout`. The client's read returns end-of-stream (`EndOfStreamException: The echo of the setup byte did not arrive.`), which is the failure shape F4 recorded.

**Evidence.**

- *The state of the failed connections, from the server, at the moment `Expire` fired* (a temporary dump of the core taken in `ManagedQuicListener.Expire`, not kept in the tree). Every failed connection on Windows, 64 in flight, looked the same: `state=WaitFinished`, `recvInitial=214` (the ClientHello), `recvHandshake=0` (no CRYPTO byte ever arrived at the Handshake level), 2 or 3 Initial packets located and opened, **1 Handshake packet opened, and it carried no CRYPTO data**, 6 to 8 1-RTT packets opened and held, `validated=True`, `inflight=0`, `staged=0`, no loss timer and no next timeout armed, 9 to 13 datagrams received in all, 0 packets that failed to open, and bytes sent well inside three times the bytes received (at most 57 percent of the limit). So the listener was not stalled, no timer was starved, no amplification limit or congestion window was in the way, and the server had everything the client sent except the packet that carries the client Finished.
- *The kernel counted the drops.* linuxmini, 64 in flight, three repeats, default buffer: `UdpRcvbufErrors` rose by **215** (41 failed attempts in the same run). With a 4 MiB receive buffer the same run raised it by **0** and failed 0 of 768. Windows reports no receive error for these drops (`netstat -s -p udp` read 0 before and after, as F4 said), which is why F4 could neither support nor rule the buffer out. On Windows the buffer is read directly instead: the new test `TheListeningSocketHasRoomForABurstOfHandshakes` failed before the change with "The listening socket holds 65536 bytes".
- *Remove the drop, the failures go.* A receive buffer of 8 MiB (Windows) or 4 MiB (linuxmini) and no other change: 0 failed in three repeats at 64 in flight on both, 906 to 1,016 conn/s on Windows and 2,149 to 2,471 on linuxmini. Those runs used a temporary environment variable that is not in the tree.
- *Keep the drop, resend the packet, the failures go.* The client change alone, default buffer: 0 failed at 64 in flight in every repeat on both operating systems, with the setup p99 at about 1.0 second (a client probe timeout; I did not trace which one) and 243 to 248 conn/s on Windows. The same drops still happen (`UdpRcvbufErrors` +221 on linuxmini); they are now recovered, slowly.
- *Deterministic.* `ALostClientFinalFlightIsSentAgainUntilTheServerHasFinished` (`QuicSimulatorTests`) lets the server's flight reach the client, drops everything the client sends next, then runs only the client's timers on a clean network. Before the change it failed with "The client has no timer left and the server has no Finished"; after, the server completes.
- *Threshold.* On linuxmini with the client change but the default buffer, `UdpRcvbufErrors` still rose by 8 at 40 in flight, so the buffer overflows below 48 there as well; what is sharp is the failure, not the drop. The 64 KiB Windows buffer holds 54 datagrams of 1,200 bytes before any per-datagram accounting, and the cell cleared at 40 and failed at 48 on both operating systems, with the exact count depending on how fast the listener drains. I did not trace the individual datagram of each failure to a drop; the chain above is the one every measurement supports and no measurement contradicts.

**Candidates from the brief, in its order, and what the evidence said.**

1. *A fixed array, pool, ring or buffer sized for a few concurrent handshakes.* The only fixed-size limit that was hit is the operating system's socket receive buffer (64 KiB on Windows). The dump above shows no staged packets and 6 to 9 held packets against a limit of 16, the connection table is a `Dictionary` with no cap, and the same listener, reassembly, ring and pool code runs 128 connections in flight clean once the socket buffer is large, so none of them is the limit between 40 and 48.
2. *A serialization point.* The listener loop and `_gate` were not blocked: every failed connection had received all it was going to receive, and none had work queued. No stack dump was needed because nothing was waiting on a thread.
3. *The handshake timer or deadline starved.* The server's timers were empty because it had nothing to resend, and the client's Handshake timer was cleared by defect (2) rather than starved. `QuicReceiveWait.Arm` was not at fault: the change in the client's loss state alone, with the same receive loops, removes the failures.
4. *Port, descriptor or ephemeral exhaustion.* One socket for the listener and one per client, all on ephemeral loopback ports. A port or descriptor limit at 48 would not let the same cell run clean at 128 in flight on linuxmini once the buffer is sized, and it does.
5. *Anti-amplification limit, initial window, flow control.* `validated=True`, `inflight=0` and bytes sent well inside three times bytes received in every dump (at most 57 percent of the limit).

**The change.**

- `QuicConnectionCore.ConfirmServerHandshake` (new, private) is the only place `HandshakeConfirmed` is set from `HandshakeComplete`, and it does so for a server only. A client sets it where RFC 9001 says, on HANDSHAKE_DONE (`QuicHandshake.cs`, already there). `HandleDatagram`, `HandleTimeout` and `AcknowledgeApplication` call it. Server behaviour is unchanged.
- `ManagedQuicListener` asks for a 4 MiB receive buffer on its socket (`ListenerReceiveBufferBytes`, through a new `receiveBufferBytes` argument of `UdpSocketTransport`). The host clamps the request (`net.core.rmem_max` on Linux, 4 MiB on linuxmini), a refusal is ignored, and the memory is used only while datagrams are queued. Client sockets keep the default.
- Not changed: congestion control, the handshake limit, the acknowledgement policy, the batch read, the `Expire` path. A dropped client `CONNECTION_CLOSE` is still not resent (the peer's idle timeout covers it); the buffer makes that drop rare, and F4's cell closes every connection.

**After the change, the churn cell** (`--filter "*QuicChurn*"`, one launch per operating system, managed arm, the cell and its configuration unchanged; F4's medians of three launches in the fourth column):

| | Concurrent 64, failed | conn/s | setup p99 | F4 before: failed, conn/s, p99 | Sequential 200, conn/s |
| --- | ---: | ---: | ---: | --- | ---: |
| Windows | **0 of 2,560** | 1,014 | 80.0 ms | 247 of 2,560, 23, 10.18 s | 407 (F4: 398) |
| linuxmini | **0 of 2,560** | 1,347 | 65.4 ms | 151 of 2,560, 9, 10.68 s | 608 (F4: 879) |

The platform arm's F4 figures for comparison: 1,566 conn/s and 68.9 ms on Windows, 711 conn/s and 21.9 ms on linuxmini. One launch is not the three-launch median F4 used, so none of this is a claim about the ratio to the platform; the platform arm was not re-run. The linuxmini sequential figure is lower than F4's median because the machine was slower in this sitting, not because of the change: an alternating A/B of the pre-change commit and the changed tree on the same machine (`probe quic-churn managed 1 200 3`, three pairs) read 561 to 706 against 588 to 736 conn/s, p50 1,307 to 1,602 against 1,282 to 1,496 µs.

`probe quic-churn managed <n> 4 3` after the change, linuxmini, every repeat 0 failed: 40 in flight 1,186 to 1,529 conn/s (p99 38 to 58 ms), 48: 1,477 to 1,677 (38 to 62 ms), 64: 1,303 to 1,407 (53 to 56 ms), 96: 1,314 to 1,481 (82 to 98 ms), 128: 1,308 to 1,354 (102 to 111 ms), and `UdpRcvbufErrors` rose by 0 across all five. Windows, 40 and 64 in flight, every repeat 0 failed, 866 to 1,058 conn/s at 40 and 939 to 1,048 at 64 (p99 43 to 65 ms and 73 to 77 ms).

**What is not done, and what was not used.**

- The brief's instruments (`dotnet-stack`, `dotnet-counters`, `dotnet-trace`, `perf`) were not run: the dump of the failed connections and the kernel's own drop counter answered the question before any thread was in doubt, and nothing was installed.
- The 1 second tail after a drop (a client probe timeout) is the cost of recovery and is not tuned here. With the buffer sized for a burst it is not reached in these runs.
- A listener on a host whose `rmem_max` is small keeps a small buffer; there the client resend is what keeps the connections alive, at a 1 second tail. Raising `rmem_max` is a host setting and was not touched.
- The two linuxmini repeats of the client-change-only run that took 30 seconds of wall time to drain the server side (the harness's 30 second budget) had 0 failed attempts; I attribute them to a dropped client `CONNECTION_CLOSE` but did not trace it. They do not occur with the buffer sized.
- Below the threshold on Windows the managed stack was slower than the platform at 32 in flight in F4 (p50 29 ms against 9 to 12 ms); that is the listener's per-datagram cost, a different matter, and unchanged here.

**Gates.** `Titanium.Quic.Tests` Release, one `dotnet test` at a time, loopback ephemeral ports, no soak variable. `TestCategory!=Slow&TestCategory!=Perf`: **250 passed, 0 failed** on Windows and on linuxmini, with `TITANIUM_UDP_OFFLOAD` unset and again with it at `0` (250 is the 248 that F5a recorded plus the two new tests). The loss, retransmission, simulator, campaign, timer, listener path (two peers, starvation, rebinding), receive wait, handshake and retry classes by name with no category filter: 84 passed on each operating system, offload unset and at 0. On linuxmini, with `TITANIUM_QUIC_PLATFORM_LISTENER=1`, `AManagedClientReachesThePlatformListener` and the parity guard passed (4 of 4), which is the case that depends on a managed client keeping its Handshake state until a platform server sends HANDSHAKE_DONE. linuxmini stayed at `powersave` and `perf_event_paranoid` was not touched.

### Churn Tier 2 confirmation: before and after c67740867

Measurement only. No product, benchmark, `TlsBenchmarkConfig`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` change. The claim under test is the largest in this sub-plan: 50 to 100 times on concurrent connection rate from two fixes, one of which changes handshake-confirmation semantics. It is re-measured independently here rather than carried forward.

**Method.** Two machines, each running two builds of its own. Windows is this PC (Windows 11 build `26300.10075`, AMD Ryzen 5 7640HS, 6 cores and 12 logical processors, .NET 10.0.15 on SDK 10.0.404, balanced power plan, concurrent workstation GC). linuxmini is Ubuntu 26.04.1 LTS, kernel `7.0.0-44-generic`, the same CPU model, 12 logical processors, .NET 10.0.15 on SDK 10.0.404, governor `powersave` confirmed before and after every launch and never changed, `/proc/sys/kernel/perf_event_paranoid` read -1 and untouched, `libmsquic` 2.6.4 from `/usr/lib/x86_64-linux-gnu`. **After** is `c67740867` in its normal checkout on each machine. **Before** is the parent `e63c2edc3`, built in a separate clean detached `git worktree` on each machine (`C:\Work\Repositories\twp-churn-before`, `/home/jehonathant/work/twp-before`), so nothing was reverted in a main checkout and the earlier run was not trusted; the worktrees were removed afterwards. Both arms use the F4 cell (`--filter "*QuicChurn*"`, benchmark-only, unchanged): `Sequential200` and `Concurrent64` at 64 in flight, one long-lived listener from `GlobalSetup`, ten measured invocations per launch, so 2,000 sequential and 2,560 concurrent attempts per launch. Three separate BenchmarkDotNet process launches per cell, per arm, per commit, per machine, run one at a time and never in parallel. Managed arm and platform arm both measured; the platform arm needs `TITANIUM_QUIC_PLATFORM_LISTENER=1`, which was set for every launch. `TITANIUM_MANAGED_AESGCM`, `TITANIUM_UDP_OFFLOAD` and `TITANIUM_SOAK_SECONDS` unset, so each managed arm carries its shipped per-OS default. Every socket is a loopback ephemeral port. **Which assembly each BenchmarkDotNet child actually loaded was checked**, because the child is a generated project built at launch time: on `c67740867` it carries `ConfirmServerHandshake`, on `e63c2edc3` it does not and `ListenerReceiveBufferBytes` is absent. Every launch in the reported set was verified this way, so the before arm is provably the parent build and not the fix. Three Windows launches per arm were taken first, in arm-at-a-time order; that set turned out to contain an unstable window (documented at the end of this section), so **the figures reported here are a second, interleaved set** of three per arm, before and after alternating, taken after the host settled. Every figure below is the median of that set's three launch values.

**Windows, managed arm, three launches each** (setup p50 and p99 in µs; failed attempts out of the attempts shown):

The launches below are that interleaved set: before, after, before, after, before, after, each with the child assembly verified.

| Launch | Concurrent 64 conn/s | Concurrent 64 p50 | Concurrent 64 p99 | Concurrent 64 failed | Sequential conn/s | Sequential p50 | Sequential p99 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Before 1 | 16 | 26,978.2 | 10,106,613.5 | 369 / 2,560 | 426 | 2,221.3 | 2,939.0 |
| Before 2 | 22 | 24,795.0 | 10,087,369.4 | 342 / 2,560 | 437 | 2,172.5 | 2,741.9 |
| Before 3 | 22 | 27,370.1 | 10,127,582.5 | 372 / 2,560 | 426 | 2,197.1 | 2,957.8 |
| **Before, median** | **22** | **26,978.2** | **10,106,613.5** | **369 (14.4%)** | **426** | **2,197.1** | **2,939.0** |
| After 1 | 1,111 | 54,325.6 | 72,155.6 | 0 / 2,560 | 58 | 2,168.1 | 2,761.6 |
| After 2 | 1,104 | 54,405.0 | 70,106.9 | 0 / 2,560 | 459 | 2,039.1 | 2,657.0 |
| After 3 | 1,061 | 56,924.4 | 77,553.1 | 0 / 2,560 | 429 | 2,194.0 | 2,880.4 |
| **After, median** | **1,104** | **54,405.0** | **72,155.6** | **0** | **429** | **2,168.1** | **2,761.6** |

**linuxmini, managed arm, three launches each** (same units):

| Launch | Concurrent 64 conn/s | Concurrent 64 p50 | Concurrent 64 p99 | Concurrent 64 failed | Sequential conn/s | Sequential p50 | Sequential p99 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Before 1 | 8 | 17,369.5 | 11,574,263.1 | 85 / 2,560 | 863 | 1,083.9 | 1,675.9 |
| Before 2 | 8 | 16,601.7 | 10,352,519.4 | 101 / 2,560 | 765 | 1,198.3 | 1,984.6 |
| Before 3 | 9 | 22,714.8 | 12,256,029.3 | 143 / 2,560 | 868 | 1,084.3 | 1,685.4 |
| **Before, median** | **8** | **17,369.5** | **11,574,263.1** | **101 (3.9%)** | **863** | **1,084.3** | **1,685.4** |
| After 1 | 1,864 | 31,643.9 | 45,501.1 | 0 / 2,560 | 837 | 1,108.5 | 1,818.9 |
| After 2 | 1,935 | 28,507.6 | 47,914.0 | 0 / 2,560 | 844 | 1,108.2 | 1,750.0 |
| After 3 | 2,057 | 30,101.7 | 37,925.3 | 0 / 2,560 | 857 | 1,097.2 | 1,696.2 |
| **After, median** | **1,935** | **30,101.7** | **47,914.0** | **0** | **844** | **1,108.2** | **1,750.0** |

**The ratios** (median of three launches; the connections-per-second ratio is after over before, so above 1.00 means the fix is faster):

| OS | Sub-case | Conn/s before | Conn/s after | **Ratio** | p99 before | p99 after |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Windows | Concurrent 64 | 22 | 1,104 | **50x** | 10.11 s | 72.2 ms |
| Windows | Sequential 200 | 426 | 429 | 1.01x | 2.94 ms | 2.76 ms |
| linuxmini | Concurrent 64 | 8 | 1,935 | **242x** | 11.57 s | 47.9 ms |
| linuxmini | Sequential 200 | 863 | 844 | 0.98x | 1.69 ms | 1.75 ms |

**Does the improvement reproduce: yes, on both machines, on the cell's medians.** Every after launch in the interleaved set completes 2,560 of 2,560 concurrent attempts with zero failures and a setup p99 in the tens of milliseconds instead of about ten seconds; every before launch in the same set fails 13 to 15 percent of its concurrent attempts and pays the 10-second handshake limit on each, which is the p99 of 10.11 to 11.57 seconds. Connections per second rise from 22 to 1,104 on Windows (**50x**) and from 8 to 1,935 on linuxmini (**242x**). The "50 to 100 times" claim is confirmed on Windows at its lower edge and exceeded on linuxmini; taken with the first, non-interleaved set, the Windows factor ranges 59x to 60x depending on which clean launches are used, so the honest statement is **at least 50x on both machines**. Sequential is unchanged: 1.01x on Windows (426 to 429) and 0.98x on linuxmini (863 to 844), which matches the earlier finding that sequential churn was already a managed win and that the fix addresses the concurrent burst.

**Against the earlier single-launch figures.** The recorded Windows figures were 23 conn/s, p99 10.18 s and 9.6 percent failed; the parent build reproduces them at **22 conn/s, p99 10.11 s and 14.4 percent failed** (369 of 2,560). The recorded linuxmini figures were 9 conn/s, p99 10.68 s and 5.9 percent failed; the parent reproduces them at **8 conn/s, p99 11.57 s and 3.9 percent failed** (101 of 2,560). Rate and the ten-second p99 agree closely on both. The failure share agrees on linuxmini and is **higher** on Windows than the recorded 9.6 percent, which is a change in the same direction as the defect and not against it.

**One contradiction, and it is about the instrument, not the fix.** On linuxmini the cell behaves as the earlier record says, without exception: all three parent launches fail (85, 101 and 143 of 2,560) and all three fixed launches pass with zero failures. **On Windows it does not.** The parent build is not uniformly failing there, and the fixed build is not uniformly clean. Across the 23 Windows full-cell launches taken in this work (each with its child assembly verified), the parent passed cleanly in 5 (999 to 1,100 conn/s, zero failures) and failed in 6 (16 to 22 conn/s, 342 to 372 failures); the fixed build passed in 10 (991 to 1,111 conn/s, zero failures) and failed in 2 (22 conn/s, 299 and 319 failures). A dedicated `probe quic-churn managed 64 4 6` separates the two builds **every** time in the same sessions (parent 21 to 23 conn/s with 23 to 46 failures per 256 attempts, five sessions and 26 repeats, no exception; fixed 647 to 1,025 conn/s with zero failures, three sessions and 18 repeats). So the defect is real, the fix addresses it, and the probe measures both deterministically; it is the **BenchmarkDotNet cell on this Windows host that is an unstable instrument**, because it reports the parent as clean roughly half the time, which a single failing launch per arm in the earlier record could not show.

The failures are not randomly scattered. They arrive in one contiguous ~70-minute window, from 14:20 to 15:25, in which **every** launch failed on **both** arms (2 full-cell launches and 10 concurrent-only launches, all with the parent's exact signature: `EndOfStreamException` on the client, `The handshake timed out` on the server, p99 ≈ 10.1 s, 301 to 359 failures), and the ten launches taken from 15:40 to 16:11 separate perfectly (fixed 1,061 to 1,111 conn/s and zero failures in 6 of 6; parent 16 to 22 conn/s and 342 to 372 failures in 4 of 4). **A simple host-load explanation does not survive the evidence**, because the deterministic `probe quic-churn` ran *inside that same window* and still separated the builds: the fixed probe ran twice in it (14:26 and 15:11) and completed 0 failures in 12 of 12 repeats, while the fixed *cell* failed six times in the same period. So whatever the window is, it is specific to the BenchmarkDotNet cell's child process and not to the machine's ability to run 64 simultaneous handshakes. What is different about that child is not established: the cell and the probe run the same connection loop, the child is a generated project referencing the same benchmark assembly, and no capture or counter was taken. **What this means for the claim: on Windows, "0 of 2,560 failed at 64 in flight" is reproduced in 10 of 12 launches and is not unconditional.** The fix removes the failure in the majority of runs, in every probe run and in every launch after the window; it is not shown to make the Windows cell immune to whatever that window was, and the earlier record's single launch per arm could not have seen this. That is a real qualification of the claim and it is not smoothed over here.

**What is not claimed.** No packet capture was taken and no counter localises the intermittent Windows failure, so the mechanism above is a hypothesis and is labelled as one. The platform arm was measured for context (concurrent 64: Windows 1,471 to 1,705 conn/s, linuxmini 564 to 1,523, zero failures on both) but is not the subject of this section. linuxmini's absolute figures vary between sittings more than between arms (sequential 765 to 868 conn/s on the parent alone), which is machine speed, not a change.

**Gates.** `Titanium.Quic.Tests` Release, one `dotnet test` at a time, `TestCategory!=Slow&TestCategory!=Perf`, loopback ephemeral ports only: **250 passed, 0 failed** on Windows and on linuxmini, with `TITANIUM_UDP_OFFLOAD` unset and again at `0`; on linuxmini also with `TITANIUM_QUIC_PLATFORM_LISTENER=1`, 250 passed, which runs `AManagedClientReachesThePlatformListener` (the managed-client-to-platform-server interop case that depends on the changed handshake confirmation). The H3 proxy tests ran on linuxmini where the platform QUIC listener works: `HandlerHttp3ProxyTests` 2 passed, `Http3BridgeTests` 11 passed, `Http3ConnectUdpTests` 3 passed, `Http3ClientCancelTests` 2 passed. On Windows those classes return early without asserting (`QuicListener.Open` binds a wildcard UDP socket, so the platform listener is not started on this PC); they report 2 passed with 0 skipped because the early return is a plain `return`, not an `Inconclusive`, so **the H3 proxy path is not exercised on Windows by this gate**.

### Managed-stack request rate

Measurement, not a new cell. Same commit on both sides of one Linux runner: the platform stack against `--managed-stack`. Re-run after the QUIC datagram path redesign: workflow run [46378182192](https://github.com/justcoding121/titanium-web-proxy/actions/runs/46378182192), head `92611a08d`, baseline and candidate the same ref, `--managed-stack` on the candidate only, cooldown 15 s. The earlier run was [46347364299](https://github.com/justcoding121/titanium-web-proxy/actions/runs/46347364299), head `aa6299f22`, steady 1.077, new-connection 1.011. Both runs use mode `compare-tls-cost`, arm filter `twp-reverse-http1-tls`, c=32, 5 pairs, alternate order, 2s warmup and 8s measure. The ratio is the median candidate requests per second divided by the median baseline. A gate passes at 1.00 or above, or from 0.98 up to 1.00 when the paired intervals overlap. This does not change the Inspector default.

Run 46378182192 (current):

- Steady state, keep-alive `twp-reverse-http1-tls-ka-tiny`: baseline median 19523.1, candidate median 20553.5, ratio 1.053. The five pair ratios are 1.468, 1.099, 0.953, 1.040, and 1.004 (median 1.040). Mean paired delta +11.28%, 95% CI [-14.23%, +36.79%]. Gate PASS. The first pair's baseline (14133.9, the cold first run) is what makes the mean large; pair 3 alone is below 1.00 (0.953).
- New connection `twp-reverse-http1-tls-nc-tiny`: baseline median 946.3, candidate median 972.9, ratio 1.028. The five pair ratios are 1.166, 1.028, 1.012, 1.003, and 1.017 (median 1.017). Mean paired delta +4.54%, 95% CI [-3.94%, +13.02%]. Gate PASS.
- `INSPECTOR_FLIP_ELIGIBLE=true`. Both gates pass. The QUIC redesign does not touch this TCP and TLS path, so the change from the earlier run (steady 1.077 to 1.053, new-connection 1.011 to 1.028) is run-to-run noise.

Run 46347364299 (earlier, before the QUIC redesign):

- Steady state: baseline median 20175.5, candidate median 21734.2, ratio 1.077. The five pair ratios are 1.482, 1.080, 1.035, 1.069, and 1.060 (median 1.069). Mean paired delta +14.51%, 95% CI [-8.95%, +37.96%]. Gate PASS.
- New connection: baseline median 987.6, candidate median 998.9, ratio 1.011. The five pair ratios are 1.124, 1.016, 1.011, 1.067, and 0.999 (median 1.016). Mean paired delta +4.33%, 95% CI [-2.12%, +10.77%]. Gate PASS.

The analyzer keep gate is a different rule (a 2% confidence-interval gain, and RSS). In the earlier run it failed ka-tiny because RSS rose 18.89% and nc-tiny because the request-rate gain sat inside the noise band; in run 46378182192 it fails ka-tiny only (RSS +17.60%) and passes nc-tiny and ka-256k. Those rows are not this parity gate. `twp-reverse-http1-tls-ka-256k` is not a gate (request rate +14.33%, noise). The linuxmini QUIC 64 KiB bulk cell is unchanged by this measurement.

### Constant-time evidence

C2 (`ScalarMultTimingDoesNotSeparateFixedFromRandom`, 100,000 samples) passed on the D1 ladder. The absolute Welch t stayed at or below 10, which is the test's bound.

### Reverse data-path parity, Part A

Sub-plan 11 Part A. No product code changed: this is a same-box baseline for the reverse data path and an attribution of the syscall count, so Parts B through E have a floor to measure against. Machine linuxmini (12 logical CPUs, `powersave`, `perf_event_paranoid` `-1`), HEAD `636bd5610`, one session, three arms, `reverse-http1-tls` (reverse H1 TLS terminate → H1 cleartext), default tiny keep-alive GET (56 B), c=32, TLS 1.3 (`TLS_AES_256_GCM_SHA384`, `http/1.1`), loopback only. The native peer is the distro package recorded in `tools/RpsLoadProbe/PERF-GATES.md`; the exact package, version and binary path are recorded there and are not repeated here.

| Arm | RPS | CPU per request | vs peer |
| --- | ---: | ---: | ---: |
| Native peer | 129,737 | 37.7 µs | 1.000 |
| Titanium, platform `SslStream` | 107,589 | 51.7 µs | 0.829 |
| Titanium, managed `TlsStream` (`--managed-stack`) | 113,070 | 48.9 µs | 0.872 |

CPU per request is `proxy_cpu_avg_pct × 12 / 100 / rps`. The managed stack is 1.051× the platform stack on RPS at equal TLS version and cipher, so this row agrees with the earlier record that the gap to the peer is shared code and not the managed TLS stack. The absolute level is lower than the published linuxmini rows because this is a 12-CPU box with the load generator, origin and proxy all sharing it, and the figures are for the ratio, not for publication.

The CPU split, from `profile-arm.sh` and `summarize-profile.py` over one 20 s window per arm (share of the proxy tree's samples; µs per request in brackets):

| Bucket | Native peer | Platform `SslStream` | Managed `TlsStream` |
| --- | ---: | ---: | ---: |
| Titanium managed code | 0.0% | 11.2% (5.2) | 10.8% (4.8) |
| .NET libraries | 0.0% | 10.1% (4.7) | 11.5% (5.1) |
| `SslStream` + OpenSSL | 6.6% (2.3) | 5.4% (2.5) | 4.0% (1.8) |
| Kernel (syscalls, net) | 71.1% (25.1) | 56.1% (26.0) | 56.6% (25.1) |
| Runtime other (alloc, casts, stubs) | 0.0% | 9.5% (4.4) | 9.6% (4.3) |
| Thread pool | 0.0% | 1.3% (0.6) | 1.3% (0.6) |
| libc / other native | 9.3% (3.3) | 6.4% (2.9) | 6.1% (2.7) |
| Native peer code | 13.0% (4.6) | 0.0% | 0.0% |
| Total | 35.3 µs | 46.3 µs | 44.4 µs |

Kernel time is the same on all three arms (25.1 to 26.0 µs), so the whole peer gap is userspace: about 5 µs of Titanium managed code, about 4.5 µs of .NET libraries and runtime, and 4.6 µs of peer code that the native arm does not pay for in this comparison. The managed stack is cheaper than the platform stack on three of the buckets (`SslStream`+OpenSSL 1.8 against 2.5 µs, Titanium managed 4.8 against 5.2, libc 2.7 against 2.9) and slightly more expensive on .NET libraries (5.1 against 4.7).

**Syscalls per request.** `sudo -n perf stat` on the proxy tree, window opened on the probe's `measure c=32` line and run for exactly the 20 s step, divided by that step's own `ok` count:

| Arm | requests | raw_syscalls:sys_enter | recvfrom | sendto | read | write | epoll_wait | futex |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Native peer | 2,594,832 | 7.401 | 1.000 | 0.000 | 2.006 | 1.003 | 1.374 | 0.000 |
| Platform `SslStream` | 2,151,845 | 10.280 | 3.986 | 1.997 | 0.000 | 0.000 | 0.634 | 0.063 |
| Managed `TlsStream` | 2,261,462 | 10.017 | 3.982 | 1.998 | 0.000 | 0.000 | 0.617 | 0.056 |

Arithmetic: platform `recvfrom` 8,576,311 / 2,151,845 = 3.986, `sendto` 4,296,901 / 2,151,845 = 1.997, `epoll_wait` 1,363,671 / 2,151,845 = 0.634, all syscalls 22,120,366 / 2,151,845 = 10.280; managed `recvfrom` 9,004,762 / 2,261,462 = 3.982, `sendto` 4,517,459 / 2,261,462 = 1.998, `epoll_wait` 1,394,858 / 2,261,462 = 0.617, all syscalls 22,653,222 / 2,261,462 = 10.017. The recorded range was `recvfrom` 3.88 to 4.07, `sendto` 1.95 to 2.04, `epoll_wait` 0.62 and about 10.3 in total, and every figure reproduces except `epoll_wait`, which lands on the same 0.62 at the precision it was recorded with. The two Titanium arms show `read`/`write` at zero because `NetworkStream` on Linux issues `recvfrom`/`sendto`; the peer's `read`/`write` are its own receive and send.

**Attribution.** Two independent instruments, same box, same load, and they agree on the leg split. Method (a) records `syscalls:sys_enter_recvfrom` and `syscalls:sys_exit_recvfrom` together with no call graph, so every enter pairs with the next exit on the same thread and nothing is lost; each fd is joined to a leg through `ss -tnpe` (socket inode → local port) and a `tid → tgid` map from `/proc/<pid>/task`, so a socket whose local port is the proxy's listen port is the client-side TLS leg and anything else is the origin leg. Method (b) runs `strace -f -y -e trace=recvfrom` and counts per fd, mapped to a leg from the same `ss` output. A call graph cannot be attached to method (a) at this event rate: 683,687 enters were recorded with `-g` against 1,229,124 without it for the same event on the same arm, so the call-site picture comes from a separate `-g` record used for labels only.

Per request, method (a), with the record's own 3 s of load as the denominator (307,085 platform requests, 313,047 managed):

| Leg | Call shape | Platform | Managed |
| --- | --- | ---: | ---: |
| client-side | TLS record read → the 63-byte request | 1.003 | 1.013 |
| client-side | 1-byte `MSG_PEEK` → `EAGAIN` | 0.997 | — |
| client-side | 1-byte `MSG_PEEK` → 1 byte | 0.006 | — |
| client-side | record read → `EAGAIN` | 0.000 | 1.005 |
| origin-side | 8 KiB read → the 189-byte response | 1.003 | 1.013 |
| origin-side | 8 KiB read → `EAGAIN` | 0.994 | 1.002 |
| client-side | total | 2.006 | 2.018 |
| origin-side | total | 1.997 | 2.015 |
| both | total | **4.003** | **4.033** |

Method (b) reproduces the productive receives and the 50/50 leg split (123,143 platform calls at 33.3/33.3/33.2 across the three shapes, 106,966 managed at 49.9/49.9) and cannot see the `EAGAIN` receives at all, because strace stops the task inside every call, so the read that would have returned `EAGAIN` is never issued once the previous read has drained the socket. The shape and the split survive; the empty-read share does not. Method (a) is the one to trust for proportions because it does not perturb the program.

Both legs contribute one empty receive per request: **1.991 platform and 2.007 managed returns of `EAGAIN` per request**, against 2.012 productive receives on the platform arm and 2.026 on the managed arm, which is exactly the one receive per leg the wire needs. So the extra ~2 reads are not a TLS record-boundary cost and they are not one peek:

- On the **origin-side** leg the empty read is Titanium code: the 8,192-byte read at `HttpStream.FillBufferWithResultCoreAsync`, called from `HttpServerStream.ReadResponseStatusFillAsync` through `HttpWebClient.ReceiveResponse` on the lite forward path, returns the 189-byte response once, and on the next keep-alive iteration the same call site issues another 8 KiB read before the next request has been forwarded. It is present in both stacks at 0.994 and 1.002 per request.
- On the **client-side** leg the platform stack's empty read is `System.Net.Security.SslStream+<EnsureFullTlsFrameAsync>` probing the record boundary with a one-byte `MSG_PEEK` (0.997 per request), which is `SslStream`'s own behaviour and not Titanium code. The managed stack does not probe: `Titanium.Tls.TlsStream.ReadAsyncSlow` reads 16,645 bytes into its ciphertext buffer and takes the record boundary from the length field, so its empty read (1.005 per request) is the next blocking read that finds an empty socket, not a peek. That is why the two stacks reach the same total by different shapes.

Part B therefore has a target of about 2.0 reads per request from a present ~4.0. The origin-side arming is the part that is Titanium code and present in both stacks, so it goes first; the client-side empty read is `SslStream`'s on one stack and `TlsStream`'s on the other, which is a separate decision.

**.NET 11.** Not installed, and not needed for this Part. `MachineInfo.EnsureWikiHostFramework` throws when `DOTNET_ROLL_FORWARD=LatestMajor` is set and the runtime is not a stable .NET 11, and `run-rps.ps1` sets exactly that variable, so every capture here ran on .NET 10.0.15. Recommendation: keep local work on .NET 10 through Part B, because the syscall count and the call-site attribution are runtime-version-insensitive and a same-box A/B is valid on either runtime; install .NET 11 on linuxmini only when a local capture has to be compared against a published row in `Performance.md`, as its own change with its own record, not inside a Part that also touches the data path.

The raw captures are under `~/p11-A` on linuxmini (per arm: `profile/` from `profile-arm.sh`, `counts/` with `perf-stat.csv` and the CSV row, `attr/` with the paired enter/exit record, the call-graph record, `snapshots.txt` and `tidmap.txt`, and `strace/` for method b), with `guards.txt`, `session.log` and `profile-summary.md` beside them. Driver and attribution tooling: `tools/managed-stack/session-a.sh`, `tools/managed-stack/attribute-recvfrom.py`.

### Reverse data-path parity, Part B

Sub-plan 11 Part B (one read per record). **No product change was made; the origin-side empty read is not Titanium arming a read early, and it cannot be removed from Titanium code.** Machine linuxmini (`powersave`, `perf_event_paranoid` `-1`), HEAD `01b76041f`, managed arm (`--managed-stack`), `reverse-http1-tls`, tiny keep-alive GET, c=32, loopback only. Because nothing changed, the before and after numbers are Part A's and there is no paired RPS run to report.

| | recvfrom per request | sendto per request | RPS | vs peer |
| --- | ---: | ---: | ---: | ---: |
| Before (Part A, managed) | 3.982 | 1.998 | 113,070 | 0.872 |
| After (no change) | 3.982 | 1.998 | 113,070 | 0.872 |
| Peer (Part A) | 1.000 | 0.000 | 129,737 | 1.000 |

**What Part A inferred, and what the code does.** Part A read the origin-side `EAGAIN` as a read armed before the next request is forwarded. The three call sites say otherwise. `H1TerminateFastForward` calls `http.SendRequest(...)` and only then `http.ReceiveResponse(...)`; `HttpWebClient.ReceiveResponse` returns at once when `Response.StatusCode != 0` and otherwise calls `HttpServerStream.ReadResponseStatus`, which parses the buffer first and calls `ReadResponseStatusFillAsync` only when the buffer has no complete status line; that loop calls `HttpStream.FillBufferWithResultCoreAsync` once per response (and, with a 189-byte response fully buffered, never again). There is no fill after the response is framed and none before the request is written, so the "empty buffer and response not yet framed" condition is already the only condition under which a read is issued.

**What the order trace shows.** `tools/managed-stack/order-origin.sh` records `sendto` and `recvfrom` enter and exit on the proxy tree for 1.5 s at c=32 and prints the next three syscalls on every origin socket after each productive 189-byte response read (153,552 responses):

| Next three syscalls on that origin socket | Share | Median gap to the first |
| --- | ---: | ---: |
| `sendto` (the forwarded request), `recvfrom` → `EAGAIN`, `recvfrom` → 189 bytes | **98.0%** | 153 µs |
| `sendto`, `recvfrom` → 189 bytes, `sendto` (the response beat the first attempt) | 1.9% | 146 µs |
| anything else | 0.1% | |

So the empty read is the first attempt of the one response read that Titanium issues after it has forwarded the request, and the 189 bytes arrive on the second `recvfrom` about 150 µs later, which is the origin's response time. Nothing is read between the response and the next `sendto`.

**Why it cannot be removed here.** .NET's `Socket.ReceiveAsync` on Linux always tries a non-blocking `recv` first when the receive queue is in the ready state, and after a productive read the queue is ready, because the socket is edge-triggered and the runtime cannot know the socket is drained. The attempt returns `EAGAIN`, the operation is queued, and the epoll thread completes it with the productive `recvfrom`. Any one blocking read therefore costs two receives (one empty, one productive) when the peer has not yet answered, on both legs and both stacks. The native peer reads only when epoll says the socket is readable, so it spends one.

A zero-byte read ahead of the real read is the only base-library way to wait for readiness, so it was tested in isolation (a loopback pair, a 150 µs peer delay, 20,100 request/response cycles, `strace -f -c`): plain read, 40,199 `recvfrom` of which 20,099 `EAGAIN`; zero-byte read then real read, 40,200 `recvfrom` of which 20,099 `EAGAIN`. The zero-byte read issues its own `recvfrom` of length 0 and that is the one that returns `EAGAIN`, so the count does not fall and the extra async operation only adds cost. Waiting with `Socket.Poll` swaps an empty `recvfrom` for a `poll`. Neither was put in the product.

**Decision: no change, BLOCKED for the user.** The change the brief asked for (arm the next read only when the buffer is empty and the response is not framed, move the arm after the request is forwarded, or skip the fill when it would block) is already how the code behaves, and the only remaining way to skip a read that would block is to know the socket is empty without a system call, which the socket API does not offer. The syscall count therefore does not fall, which is the revert condition. The two ways forward are outside Part B's scope and need a decision: a socket engine that reads on readiness, which is Part E (the io_uring experiment) or a readiness-driven engine under the proxy's own read path, or accepting about 4 receives per request as the cost of the .NET socket model. The client-side empty read has the same cause on the managed stack (`Titanium.Tls.TlsStream.ReadAsyncSlow` is a blocking read that finds an empty socket) and the platform stack's one-byte `MSG_PEEK` is `SslStream`'s own. Part C and later were not started.

Raw files: `~/p11-B/order` on linuxmini (`io.script.txt`, `ss.txt`, `probe.log`). Tool: `tools/managed-stack/order-origin.sh` (set `ANALYZE_ONLY=1` to re-read an existing record).

### Reverse data-path parity, Part C

Sub-plan 11 Part C (fewer packets per request). Machine linuxmini (12 logical CPUs, `powersave`, `perf_event_paranoid` `-1`), managed arm (`--managed-stack`), `reverse-http1-tls` (reverse H1 TLS terminate to H1 cleartext), tiny keep-alive GET, c=32, TLS 1.3, loopback only, .NET 10.0.15. Part B shipped nothing, so Part C starts from HEAD `ec75078c8`. Each item is one commit, judged on a paired, alternated A/B (`tools/managed-stack/part-c-ab.sh`, analysed by `tools/managed-stack/part-c-analyze.py`): the probe starts, waits for its `measure c=32` line, and `/proc/net/snmp` Tcp `OutSegs`/`InSegs` are read before and after exactly the 20 s measure window, then divided by that window's own `ok` count, so packets per request is a recorded number. A second set of runs per item repeats the same pairs under `sudo -n perf stat` on the proxy tree for `sendto`, `recvfrom`, `epoll_wait` and all syscalls per request (the tracepoints cost time, so RPS comes from the runs without them). The keep bar is the sub-plan's: at least 2% RPS with a 95% interval that excludes zero, p99 and RSS no worse, zero errors; a syscall or packet reduction without an RPS gain is kept as a defect fix; a miss with no reduction is reverted.

**The floor on this row is already reached.** One request is four TCP segments: the client's request, the forwarded request, the origin's response, and the proxy's response. Every run on every variant below records `OutSegs` per request of 3.999 to 4.000 and the same for `InSegs`, which means there is no standalone ACK in the count (loopback piggybacks them on the data segments) and no message is split across two segments. `sendto` is 1.99 per request, one write per leg. The two items after this one change how many writes a message needs, and on a message that is already one write there is nothing left for them to remove on this row.

#### Item 1: `NoDelay` per socket role

Change: `ProxyServer.ClientNoDelay` and `ProxyServer.OriginNoDelay` (`bool?`, null inherits `NoDelay`) decide `TCP_NODELAY` for accepted client sockets (`TryArmAcceptedClient`) and for sockets opened to origins or upstream proxies (`TcpConnectionFactory`). The same two keys are in the config file under `pooling` (`clientNoDelay`, `originNoDelay`) so a latency-sensitive deployment can opt one role out without touching the other. Defaults are unchanged: `NoDelay` stays true and both roles inherit it. The probe reads `TWP_RPS_CLIENT_NODELAY=0` and `TWP_RPS_ORIGIN_NODELAY=0` to turn Nagle on for one role, which is what lets the same binary run both sides of a pair. `strace -f -e trace=setsockopt` confirms the knob reaches the sockets: default 25 `TCP_NODELAY` writes of 1 and none of 0; client role off 16 and 9; origin role off 21 and 4 (c=4, 2 s).

Same build on both sides, 6 pairs for RPS (A = default, B = Nagle on for the role), 3 pairs with `perf stat`. Medians, paired interval is the mean of the per-pair percent change with its Student-t 95% interval:

| Variant (B) | RPS A | RPS B | Paired delta, 95% interval | p99 A to B (ms) | RSS A to B (MB) | OutSegs per request A to B | Errors |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Client-facing Nagle on | 119,098 | 118,614 | +0.23%, [-1.88, +2.34] | 0.840 to 0.830 | 122.7 to 123.7 | 3.999 to 3.999 | 0 |
| Origin-facing Nagle on | 119,466 | 119,397 | -0.10%, [-1.92, +1.72] | 0.840 to 0.840 | 125.4 to 124.6 | 4.000 to 4.000 | 0 |
| Both roles Nagle on | 117,607 | 118,966 | +1.53%, [-0.88, +3.95] | 0.850 to 0.840 | 122.2 to 122.5 | 3.999 to 3.999 | 0 |

Syscalls per request, `perf stat` runs (3 pairs, medians, A to B):

| Variant (B) | `sendto` | `recvfrom` | `epoll_wait` | all syscalls |
| --- | ---: | ---: | ---: | ---: |
| Client-facing Nagle on | 1.993 to 1.994 | 3.974 to 3.975 | 0.638 to 0.635 | 10.045 to 10.117 |
| Origin-facing Nagle on | 1.994 to 1.994 | 3.975 to 3.975 | 0.641 to 0.631 | 10.101 to 10.051 |
| Both roles Nagle on | 1.994 to 1.995 | 3.976 to 3.978 | 0.635 to 0.636 | 10.035 to 10.010 |

**Decision: default unchanged for both roles; the per-role knob is kept.** With Nagle on, autocork has nothing to merge: each leg writes its message once, so `sendto` is 1.99 per request and the segment count is 4.00 whichever way the socket is set. No role gains 2% (the largest paired change, +1.53% with both roles on, has an interval from -0.88 to +3.95), so the measurement does not support moving the default for either role, and Nagle on adds a delayed-ACK stall risk on a request that is ever split. The knob itself is a feature rather than a tuning entry, so it ships with the default untouched and a unit test for the role resolution. Absolute RPS in this session (about 119,000) is higher than Part A's 113,070 because the box was in a different state; the figures are for the paired ratio only, and the peer comparison is repeated at the end of Part C in the same session. Raw files: `~/p11-C/item1` on linuxmini (`client`, `origin`, `both`, each with `rps/` and `counters/`). Tools: `tools/managed-stack/part-c-item1.sh`, `part-c-nodelay-check.sh`.

#### Item 2: header and body in one write

Before the change, three paths still wrote a header block and then, separately, its body: a response whose body is relayed from the origin (known length above the 64 KiB in-memory limit, or an origin that is read in pieces), a request with a body forwarded to the origin (the POST row), and a chunked response held in memory. Each of those is two `sendto` and two segments on a loopback TCP socket with `NoDelay` set, because the headers leave before the body is written.

Change: a network `HttpStream` can now hold a header block (`TryDeferHeaders`) and send it together with the next write, so the headers and the first body bytes are one transport write. Holding is allowed only when the first body bytes are already in the read buffer (`DataAvailable`), so a hold never waits on the network. A hold is released by the next write (one `WriteAsync` of headers plus body, capped at 32 KiB), by `FlushPendingHeadersAsync`, by any read on the same stream (`ReadAsyncSlow` and `FillBufferWithResultAsync` flush first), and is dropped on dispose. It is not used for `Expect: 100-continue`, for a body-write hook, or when a multipart observer is attached, so those paths keep their ordering. A chunked response held in memory (64 KiB or less) is now built as one buffer, with the same bytes as before, and written once. The lite forward path (`H1TerminateFastForward`) and the fast-response write use the same hold. Ten unit tests in `HttpStreamDeferredHeadersTests` count transport writes: held headers plus body 1 write, flush and read both release, a body over 32 KiB takes 2, dispose drops the hold, buffered chunked with and without trailers 1 write (a forbidden trailer fails before any write), relayed body 1 versus 2 without it.

Baseline build `de25c27ef` against the candidate on the managed arm, 6 pairs for RPS and 3 pairs with `perf stat` for syscalls, alternated A,B. Medians; paired delta is the mean per-pair change with its Student-t 95% interval:

| Row | RPS A to B | Paired delta, 95% interval | p99 A to B (ms) | RSS A to B (MB) | CPU per request A to B (us) | OutSegs per request A to B | `sendto` per request A to B | `recvfrom` per request A to B | Errors |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Headline (tiny GET) | 117,726 to 117,719 | +0.13%, [-1.76, +2.02] | 0.850 to 0.850 | 124.2 to 121.9 | 40.3 to 40.6 | 4.000 to 4.000 | 1.994 to 1.994 | 3.977 to 3.975 | 0 |
| 128 KiB response (relayed) | 14,201 to 14,213 | +0.28%, [-2.55, +3.10] | 10.45 to 10.72 | 136.9 to 142.1 | 175.3 to 169.7 (-3.5%, [-4.36, -2.62]) | 12.099 to 11.023 (-8.9%) | 4.987 to 3.989 (-20.0%) | 5.979 to 5.977 | 0 |
| POST, 1 KiB body | 73,167 to 102,834 | +41.26%, [+38.31, +44.21] | 1.165 to 0.945 (-17.8%) | 126.0 to 126.6 | 65.8 to 46.9 (-28.6%) | 7.996 to 4.000 (-50.0%) | 3.990 to 1.995 (-50.0%) | 3.979 to 3.972 | 0 |

The `perf stat` runs carry the same direction for RPS (headline -0.32%, [-3.47, +2.84]; 128 KiB +4.77%, [-1.84, +11.37]; POST +38.32%, [+26.17, +50.48]).

**Decision: kept.** The POST row clears the 2% bar by a wide margin (+41%, interval well above zero, p99 and CPU per request down, RSS flat, zero errors) because the old path put the request headers and the 1 KiB body in two segments, which is also two more wakeups and two more receives on the origin. The headline row, which is already at its floor of 4.00 segments and 1.99 `sendto`, does not move (interval spans zero, segments and syscalls identical), so there is no regression there. The 128 KiB row removes a `sendto` per request and 8.9% of the segments and 3.5% of CPU per request with a significant interval, but its RPS delta is inside the noise (+0.28%, [-2.55, +3.10]); that part is kept as a defect fix on the sendto and segment count. Raw files: `~/p11-C/item2` on linuxmini (`headline`, `large`, `post`, each with `rps/` and `counters/`). Tools: `tools/managed-stack/part-c-item.sh`, `part-c-arms.sh`.

#### Item 3: the flush rule

Audit of `HttpStream.Write.cs` and every writer that reaches it. The rule is: `WriteHeadersAsync` flushes the base stream after the header block only when the stream is not a `NetworkStream`, `SslStream` or `TlsStream`; a write failure on those three is suppressed, on any other stream it is rethrown. What that does, path by path:

- **Socket streams (every production H1 connection: client side, origin side, upstream proxy, Unix domain origin).** No flush is issued, and a flush on those three types is not a transport write in any case (`NetworkStream.FlushAsync` and `TlsStream.FlushAsync` return a completed task, `SslStream` forwards to the same no-op). The rule therefore cannot produce a second transport write on a socket.
- **Streams that are not sockets** (in-memory sinks in `SessionEventArgs`, the null placeholder used by the H3 and fast-forward paths, test streams). The header block is flushed once. With a body of 64 KiB or less the headers and the body already leave in one write (item 2 extended this to chunked bodies), so the flush follows one write and no byte is sent twice; a stream with an internal buffer transmits once.
- **Remaining two-write cases on a socket**, none of which a flush rule can remove: `Expect: 100-continue` (the headers must be seen before the client sends the body), a request or response whose body has not arrived yet (holding the headers would only delay them), a held header block followed by a piece above 32 KiB (copying it behind the headers costs more than the extra write), and a body above 64 KiB that is already in memory. The last one is pinned by a unit test so a later change that alters it is a visible decision.

Per leg after item 2, `perf stat` `sendto` per request on the three measured rows (medians of 3 pairs): 1.994 headline, 1.995 POST with a 1 KiB body (was 3.990), 3.989 for a 128 KiB response (was 4.987; the client leg carries 3 writes of the 64 KiB copy grain behind the held headers, the forwarded request carries 1). No row has a leg with a second write that a flush or a header split causes. Three unit tests pin the audit (`FlushRule_*` in `HttpStreamDeferredHeadersTests`): a 64 KiB buffered body on a non-socket stream is one write and one flush, 64 KiB plus one byte is two writes, and a message followed by a header-only write on a socket stream is two writes in total.

**Decision: no product change.** Nothing in the rule creates a second transport write on a socket stream, so the 2% bar cannot be met by touching it and there is no syscall or segment to remove (the numbers above are item 2's, unchanged). Changing the rule for non-socket streams would alter no measured row, so it was not made. The commit carries the audit and the three pinning tests only. The H2 to H1 bridge (`Http2ToHttp11BridgeHandler`) and the H3 origin bridge write the request header block and then stream the body from a channel; holding the headers there would wait on a channel that may be empty, and no row of the probe drives it, so it is left as an open item for Part D or a later pass rather than shipped without a measurement.

#### Item 4: syscalls and packets after Part C, and the three arms

Check that `sendto` per request did not rise and that packets fell, from the item 2 runs (baseline `de25c27ef` against the Part C build, medians of 3 `perf stat` pairs; the segment column comes from the 6 RPS pairs):

| Row | `sendto` per request | `recvfrom` per request | OutSegs per request |
| --- | ---: | ---: | ---: |
| Headline (tiny GET) | 1.994 to 1.994 | 3.977 to 3.975 | 4.000 to 4.000 (at the floor) |
| POST, 1 KiB body | 3.990 to 1.995 | 3.979 to 3.972 | 7.996 to 4.000 |
| 128 KiB response | 4.987 to 3.989 | 5.979 to 5.977 | 12.099 to 11.023 |

`sendto` did not rise on any row and packets fell on the two rows that had a split message; the headline row, which was already at four segments per request, is unchanged. `recvfrom` per request is untouched (Part B is blocked, nothing in Part C reads differently).

Three arms on one build and one box, 5 paired alternated runs each, headline row (reverse H1 TLS terminate to H1 cleartext, c=32, TLS 1.3, loopback). Before is the build before item 2 (`de25c27ef`, which already carries the item 1 knob with its default unchanged), after is the Part C build:

| Pair | RPS ratio managed to other arm, before | RPS ratio, after | Managed RPS before to after | Other arm RPS before to after |
| --- | ---: | ---: | ---: | ---: |
| Managed over native peer | 0.825, [0.815, 0.834] | 0.831, [0.811, 0.847] | 118,340 to 119,039 | 144,018 to 143,712 |
| Managed over platform `SslStream` | 1.028, [1.008, 1.065] | 1.035, [1.023, 1.051] | 118,229 to 118,125 | 113,870 to 114,063 |

CPU per request after: managed 40.2 us, peer 32.9 us, platform 42.8 us; p99 0.83, 0.96, 0.86 ms; RSS 123, 187, 110 MB; zero errors on every arm; OutSegs per request 4.000, 4.024, 3.999.

**Part C result.** Item 1 shipped a per-role `NoDelay` knob with unchanged defaults (no role reached 2%). Item 2 is the only item that moved a number: POST with a 1 KiB body is +41% RPS with half the segments and half the `sendto`, a 128 KiB response loses one `sendto` and 8.9% of its segments, and the headline row is unchanged. Item 3 found nothing to change on a socket stream. The headline row cannot gain from Part C because it already sits at the floor of four segments and two `sendto` per request, so the managed to peer ratio stays at about 0.83 (before 0.825, after 0.831, intervals overlap) and the managed arm stays about 3.5% ahead of the platform arm. The gap to the native peer on this row is the 3.975 receives per request (Part B, blocked), the CPU per request (40.2 against 32.9 us) and the user-space TLS cost, not packets. Raw files: `~/p11-C/arms-before` and `~/p11-C/arms-after` on linuxmini (`managed-vs-peer`, `managed-vs-platform`). Tool: `tools/managed-stack/part-c-arms.sh` with `PEER_MODE` set to the native-peer probe mode for the same wire.

One integration test failed in a full Release run of `Titanium.Web.Proxy.IntegrationTests` on Windows (`Http2CopyConnectUdpMasqueFatGapTests.ConnectUdp_AcceptConnectUdp_RelaysDatagram`: the raw H2 client's TLS handshake got "No common application protocol" before any proxy byte was written) and passes when its class runs alone (3 of 3). It fails at ALPN negotiation of the test's own client, ahead of every code path Part C touches; the rest of the run is 1,434 passed, 205 skipped.

### Part C regression check: the H2 CONNECT-UDP test in the full integration run

The one failure in the Release integration run at `e4d70f787` was `Http2CopyConnectUdpMasqueFatGapTests.ConnectUdp_AcceptConnectUdp_RelaysDatagram`: the raw H2 client's TLS handshake reported "No common application protocol" before any proxy byte was written. It passed 3 of 3 with its class run alone, and it had not been run before Part C. The question was whether a Part C commit caused it.

Method: a detached worktree at `ec75078c8` (the last commit with no Part C product change; `git worktree add`, removed afterwards), a Release build of `Titanium.Web.Proxy.IntegrationTests` there, then `dotnet test --no-build` on that tree, one run at a time, with the filter the HEAD run used (`TestCategory!=Slow&TestCategory!=Perf`). The test project is identical between the two trees.

| Tree | Class alone | Full integration suite |
| --- | --- | --- |
| `ec75078c8`, before Part C | 3 of 3 passed | 3 runs: run 1 failed that one test (1 failed, 1,434 passed, 205 skipped, 1,640 total, 28 min 3 s); runs 2 and 3 passed (1,435 passed, 205 skipped, 28 min 2 s each) |
| `e4d70f787`, HEAD | 3 of 3 passed | 1 run: that one test failed (1,434 passed, 205 skipped) |

Run 1 on the pre-Part-C tree failed on the same test with the same message (`No common application protocol exists between the client and the server`, thrown from `Http2RawClient.ConnectAsync`) and the same totals as the HEAD run. **Verdict: pre-existing, not a Part C regression.** The test fails inside the full suite on a tree that has no Part C code in it, and it passes in a majority of full runs on both sides of the boundary that matter here, so nothing was reverted or fixed in this sub-plan. It is a flaky, order-dependent test (6 of 6 passes alone on the two trees, 1 failure in 3 full runs before Part C, 1 in 1 at HEAD); the cause was not isolated, the HEAD side has one full-suite sample only, and this result is not used to justify any other change.

### Reverse data-path parity, Part D

Sub-plan 11 Part D (per-request userspace cost). **Nothing was kept; both items that ran missed the keep bar and were reverted, and the stop rule ended Part D.** Machine linuxmini (12 logical CPUs, `powersave`, `perf_event_paranoid` `-1`), HEAD `e4d70f787`, managed arm (`--managed-stack`), `reverse-http1-tls`, tiny keep-alive GET, c=32, TLS 1.3, loopback only, .NET 10.0.15. The keep bar per item is the sub-plan's: at least 2% RPS with a 95% interval that excludes zero, p99 and RSS no worse, zero errors, with `sendto` and `recvfrom` per request recorded next to RPS.

#### The profile the cuts were chosen from

Same harness as Part A: `profile-arm.sh` on the managed arm (`tools/managed-stack/part-d-profile.sh`), `DOTNET_PerfMapEnabled=1`, `DOTNET_EnableWriteXorExecute=0`, one 20 s `perf record -F 997 -e cycles -g --call-graph fp` window over the proxy tree (that capture ran at 104,273 RPS, p99 0.96 ms, 0 errors, 44.0 us of CPU per request). `tools/managed-stack/part-d-active-cpu.py` drops every sample whose stack contains `sched_yield` or `LowLevelLifoSemaphore::Wait` before computing a share: 110,267 samples, 14,834 dropped (13.5%), **95,433 active**. Shares below are of those.

| Leaf bucket | Share of active CPU |
| --- | ---: |
| Kernel (syscalls, TCP, netfilter) | 51.8% |
| Titanium managed code | 14.2% |
| .NET libraries and stubs | 11.0% |
| `libcoreclr` | 10.8% |
| OpenSSL (the AES-GCM calls under `TlsRecordProtector`) | 5.2% |
| libc / other native | 3.4% |
| unattributed | 3.7% |

Top userspace leaf frames:

| Share | Frame | What it is |
| ---: | --- | --- |
| 5.00% | `libcoreclr` `0x46df45` (stripped) | One instruction. Its stack ends in `PortableThreadPool.WorkerThread.WorkerThreadStart` (4.94% under that parent on a second capture with `DOTNET_ReadyToRun=0`, which names the precompiled CoreLib frames), so it is the idle thread-pool worker loop, not request work. It is not covered by the two exclusions the brief names, because the idle wait in precompiled CoreLib has no JIT symbol. |
| 3.20% | `__syscall_cancel` (libc) | The syscall wrapper; the cost of the roughly 10 system calls per request, which Part B showed cannot be removed from Titanium code |
| 2.01% / 0.70% | `ERR_clear_error`, `CRYPTO_free` (libcrypto) | Per AES-GCM call, from `Titanium.Tls.TlsRecordProtector` (one call per record, two legs, both directions) |
| 0.92% / 0.64% | `SocketAsyncEngine.Execute`, `ThreadPoolWorkQueue.Dispatch` | .NET socket and thread-pool dispatch |
| 0.64% | `RequestResponseBase.get_ContentLength` | A header lookup and a parse on every call (called from `HasBody`, `SetOriginalHeaders` and the framing code) |
| 0.62% | `ForwardH1TerminateLiteAsync` state machine | The lite forward itself |
| 0.59% | `HttpClientStream.WriteResponseWithWireBodyAsync` | |
| 0.57% / 0.50% | `TlsRecordProtector.TryUnprotect`, `Protect` | |
| 0.53% / 0.51% / 0.49% / 0.44% | `FillBufferWithResultCoreAsync`, `HeaderCollection.AddHeader`, `ReceiveResponseAfterStatus`, `KnownHeader.Equals` | |
| **0.41%** | **`CastHelpers.IsInstanceOfClass`** | **the cast the plan names (0.28% on the `ReadyToRun=0` capture)** |

The plan's "cast and interface dispatch under the async stream state machines" is real but small, and most of it is not Titanium code. By nearest named caller, `IsInstanceOfClass` is `AsyncTaskMethodBuilder<T>.AwaitUnsafeOnCompleted` under `FillBufferWithResultCoreAsync` (0.07%), `TlsStream.ReadAsyncSlow` (0.05%) and `ForwardH1TerminateLiteAsync` (0.03%), which are framework builder checks, and only `HandleHttpSessionRequest` (0.05%) and the lite state machine itself are Titanium-owned. The interface dispatch shows up as the virtual-stub resolver at 0.19%, called from `Task.RunContinuations` in the framework. Inside `ForwardH1TerminateLiteAsync` the `connection.Stream is HttpStream` tests are static upcasts of a sealed `HttpServerStream` and compile to a null check, so there is no cast there to cut. Together the Titanium-owned cast checks are well under 0.2% of active CPU, which is below the noise of the A/B (a single pair moves by 1 to 3%).

Allocation, from the `gc-verbose` window of the same capture (AllocationTick, 5.13 GB sampled over 20.04 s; 2,355 bytes per request by the counters): `HttpHeader` 19.4%; async state-machine boxes for `ForwardH1TerminateLiteAsync` 14.5%, `FillBufferWithResultCoreAsync` 12.0%, `FillBufferAsyncSlow` 10.1%, `ReadRequestLineFillAsync` 7.9%, `ReceiveResponseSlowAsync` 7.8%, `ReadResponseStatusFillAsync` 7.6% and `TlsStream.ReadAsyncSlow` 7.0% (together 66.9%); `byte[]` 10.1%; `string` 3.6%. GC itself is 0.1% of the CPU samples, with gen0 collections at 35.1 per second and 19.6 ms of pause per second.

The plan's order was cast first, allocation second, Titanium managed code last. The sample reorders the first two: allocation is two thirds of the bytes and the cast is 0.41%, so the allocation item ran first and the cast item second. The 14.2% of Titanium managed code is spread over about thirty frames none above 0.64%, which is why it stays last.

#### Item 1: pool the per-request async state boxes (reverted)

Change (`dc2959edc`): `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]` on `FillBufferWithResultCoreAsync`, `FillBufferAsyncSlow`, `ReadRequestLineFillAsync`, `ReadResponseStatusFillAsync`, `Titanium.Tls.TlsStream.ReadAsyncSlow`, the non-generic builder on `ReceiveResponseSlowAsync`, and `ForwardH1TerminateLiteAsync` moved from `Task<bool>` to `ValueTask<bool>` with the generic builder (its one caller awaits it once; the one reflection test was updated). Each of these is awaited exactly once, so a pooled box cannot be consumed twice. Baseline build `e4d70f787` against the candidate, 6 paired and alternated RPS runs, then 3 pairs under `perf stat`:

| Metric | A (baseline) | B (pooled) | Paired delta, 95% interval |
| --- | ---: | ---: | --- |
| RPS (median) | 107,223 | 106,691 | **-0.37%, [-1.51, +0.77]** |
| CPU per request, us | 40.74 | 41.41 | +1.21%, [-0.05, +2.48] |
| p99, ms | 0.935 | 1.045 | **+12.21%, [+6.43, +18.00]** (worse) |
| RSS, MB | 122.5 | 124.4 | +1.47%, [-0.62, +3.55] |
| OutSegs per request | 3.999 | 4.000 | |
| `sendto` per request (`perf stat`) | 1.994 | 1.995 | |
| `recvfrom` per request | 3.975 | 3.977 | |
| `epoll_wait` per request | 0.658 | 0.652 | |
| all syscalls per request | 9.859 | 9.882 | |
| errors | 0 | 0 | |

Pair RPS (A, B): (107,383, 108,138), (108,875, 107,733), (108,119, 105,828), (106,804, 106,354), (104,632, 105,351), (107,063, 107,027). The mechanism worked and the number did not move. On the profile capture the pooled build allocated **1,205 bytes per request against 2,355 (-48.8%)**, gen0 collections fell from 35.1 to 22.3 per second and GC pause from 19.6 to 16.9 ms per second, yet the capture's RPS was 104,101 against 104,273 and CPU per request 43.6 against 44.0 us. **Decision: reverted** (`3bcef6e9a`). It misses the 2% bar, p99 is worse by a significant 12%, the syscall counts are the same. Allocation is not what limits this row: with GC at 0.1% of samples, halving the bytes bought 0.9% of CPU per request in the capture and no RPS. The worse p99 is not explained by the data; one guess, not tested, is the pool's hand-off between the thread that completes a read and the worker that continues.

#### Item 2: resolve the transparent endpoint once per connection (reverted)

Change (`c6af3b58d`): `HandleHttpSessionRequest` took `endPoint is TransparentBaseProxyEndPoint {..}`, `CanUseH1TerminateLite` took `endPoint is not TransparentBaseProxyEndPoint {..}`, and the call took `(TransparentBaseProxyEndPoint)endPoint`, three class-hierarchy checks per request. The keep-alive loop now resolves `transparentEndPoint` once per connection and passes it to a typed overload of `CanUseH1TerminateLite` and to the forward (the `ProxyEndPoint` overload stays for its callers and tests); the four `connection.Stream is HttpStream x && x.DataAvailable` patterns were reduced to `connection.Stream.DataAvailable`. Same pairing as item 1:

| Metric | A (baseline) | B (candidate) | Paired delta, 95% interval |
| --- | ---: | ---: | --- |
| RPS (median) | 107,668 | 106,050 | **-2.25%, [-4.81, +0.32]** |
| CPU per request, us | 40.75 | 41.31 | +1.47%, [-0.17, +3.11] |
| p99, ms | 0.910 | 0.930 | +2.96%, [-1.96, +7.88] |
| RSS, MB | 123.4 | 124.1 | -0.23%, [-3.61, +3.15] |
| OutSegs per request | 4.000 | 4.000 | |
| `sendto` per request (`perf stat`) | 1.994 | 1.995 | |
| `recvfrom` per request | 3.975 | 3.976 | |
| all syscalls per request | 10.036 | 10.136 | |
| errors | 0 | 0 | |

Pair RPS (A, B): (107,779, 107,788), (107,113, 103,192), (109,373, 102,553), (105,999, 105,898), (109,138, 106,202), (107,557, 106,697). **Decision: reverted** (`fba059a5b`). The sample predicted this: the whole cast family is 0.41% of active CPU and the Titanium-owned part of it is under 0.2%, so the change cannot reach the 2% bar and the measured -2.25% is run-to-run noise on the wrong side of zero (the interval spans zero), not a cost of the change.

#### Stop rule and what did not run

Items 1 and 2 are consecutive and neither moved RPS or the syscall count (`sendto` 1.994 to 1.995 and `recvfrom` 3.975 to 3.977 and 3.976), so Part D stops here. The third item, the 4.6 us of Titanium managed code (`ContentLength` parsed on every call, the header dictionary lookups, `AddHeader`, `KnownHeader.Equals`, the per-message `Content-Length` string in the framing check, and the `HttpHeader` objects at 19.4% of the bytes), did not run: no frame in it is above 0.64% of active CPU, and item 1 has just shown that removing half of the allocation bytes does not move the row.

**Where the gap to the peer stands.** Unchanged product at `e4d70f787`, five paired and alternated runs of the managed arm against the native peer on the same wire in this session: 100,952 against 128,133 RPS (medians), managed over peer **0.807** (mean of the pair ratios, 95% interval [0.772, 0.842], median 0.795), CPU per request 43.3 against 33.4 us, p99 1.00 against 1.14 ms, RSS 123 against 186 MB, OutSegs per request 4.000 against 4.024, zero errors. Part C measured 0.831 on a different state of the box; the two intervals overlap. The userspace cost that Part D could reach is a few percent of the 43.3 us; the rest of the gap is kernel time, which is the same on every arm (Part A), and the receive count Part B left to Part E.

Raw files: `~/p11-D` on linuxmini (`base/` and `base-r2r0/` with the `profile-arm.sh` output, `perf.data.gz`, `active-cpu.txt`, `active-cpu2.txt`, `alloc-by-type.tsv`; `item1/headline`, `item2/headline` with `rps/` and `counters/`; `item1-prof/` with the pooled-build capture; `sum/summary.md`; `arms/managed-vs-peer`). Tools: `tools/managed-stack/part-d-profile.sh`, `part-d-active-cpu.py`, `part-d-parents.py`; the A/B reuses `part-c-ab.sh`, `part-c-item.sh` and `part-c-analyze.py`.

### Reverse data-path parity, Part E

Sub-plan 11 Part E (an io_uring socket engine for the reverse H1 TLS data path). **The engine was built, passed its tests and ran the proxy's integration suite with the flag on, and then missed the keep bar: it was reverted (spike `03048f8c7`, revert `64de4f7d1`) and no second ring design was tried.** Machine linuxmini (12 logical CPUs, `powersave`, `perf_event_paranoid` `-1`, kernel 7.0.0-44, locked-memory limit 8 MiB), HEAD at the start `18d902df4`, managed arm (`--managed-stack`), `reverse-http1-tls`, tiny keep-alive GET, c=32, TLS 1.3, loopback only, .NET 10.0.15. Judged the way the sub-plan says: at least 2% RPS with a 95% interval that excludes zero, p99 and RSS no worse, zero errors, and the syscall count falling, with `sendto` and `recvfrom` per request next to RPS. The same RpsLoadProbe binary was used for both sides; the candidate side differs only by `TITANIUM_URING=1`.

#### The ceiling, stated before building

Part D found the removable path (`__syscall_cancel`, `do_syscall_64`, `entry_SYSCALL_64`, `arch_exit_to_user_mode_prepare`, `fdget`) at about 5.9% of all samples and about 10% of active CPU, and found that none of it reduces packet count, TCP work or netfilter, which are about two thirds of kernel time. So the expectation written down first was a few percent, and a much larger win would be suspicious until repeated. The row was already at its floor of 4.00 segments per request, so the only lever was the system-call count.

#### What was built

A new project `src/Titanium.Net.Uring` (all native calls live there, none in `Titanium.Web.Proxy`; Linux only; x64 and arm64), with its own tests in `tests/Titanium.Net.Uring.Tests`. Raw `io_uring_setup`, `io_uring_enter` and `io_uring_register` through libc `syscall()`, no library dependency.

- **Gate.** Off by default. `TITANIUM_URING=1` asks for it, `TITANIUM_URING=0` or absence leaves it off, any other OS never asks. The first use starts the rings and runs a probe: each ring must be created, the registered send buffer must pin, and a loopback pair must accept, connect, send and receive through the engine itself. Any failure leaves the engine off for the life of the process and every caller keeps the portable socket path. Tests exercise each refusal (ring creation, registered-buffer pin, loopback probe) and a fall-back to the framework socket.
- **Rings.** One shared ring per loop thread (1 to 3 rings, from the processor count, `TITANIUM_URING_RINGS` overrides), `SINGLE_ISSUER` and `DEFER_TASKRUN` where the kernel takes them, 1,024 submission and 4,096 completion entries. Each loop turn drains the work staged by callers, prepares it, makes one `io_uring_enter` that submits everything and waits for completions (a 250 ms timeout through `EXT_ARG`, an eventfd read as the wake-up), then reaps. Callers only stage work under a lock and wake the loop when it is parked.
- **Accept.** One multishot accept per listening socket, so a burst of connections costs no submission per connection; cancelling it and waiting for the kernel to let go of the listening socket is part of stopping the listener.
- **Receive.** A provided-buffer ring (128 buffers of 16 KiB per ring) with `IOSQE_BUFFER_SELECT`, so an idle connection holds no buffer and the kernel picks one when bytes arrive.
- **Send.** Writes are copied into a registered, pinned slab (64 slots of 4 KiB and 16 of 32 KiB per ring; the memory counts against the 8 MiB locked-memory limit, which an earlier, twice-as-large slab exhausted across test runs) and sent with ordinary `SEND`. The probe found that the kernel does not take the fixed-buffer flag on a plain send (the completion did not return the byte count), so the registered slab is pinned and probed but the sends do not use the fixed-buffer path; zero-copy send was not tried, because it is a second design. A write that finds no slot is sent from a pinned array. A queue past 1 MiB makes the writer wait until it is under 512 KiB, so a peer that does not read slows the writer the way a full socket buffer does.
- **Connect.** `IORING_OP_CONNECT` on the ring, then the connected descriptor is duplicated into a new `Socket` the framework sees as connected, which also keeps origin sockets out of the framework's epoll registration.
- **Proxy integration.** The accept loop, the ClientHello readiness wait, the client stream, the origin connect and the origin stream call into the engine when it is on; the close paths flush the queued writes and release the socket first. No `Task.Run`, `Channel` or `Pipe` was added to the proxy path, and no native call outside the new project.

**Disclosed deviation from "not a Stream handed to SslStream".** The proxy's existing code checks `is NetworkStream` in several places, so the engine's stream (`UringNetworkStream`) derives from `NetworkStream`. It is a thin adapter: reads and writes call the ring owner directly, and writes are queued, not submitted, so there is still one submit per loop turn and not one per record. SslStream sits on top of it as it sits on any stream. The batching the rule protects survived, but the adapter exists, and the cost of the adapter and the thread hand-offs below is part of the result.

Things the build had to get right that the plan did not name: the fixed-buffer probe must not wait for a second completion that never comes; closing a `Socket` waits for every other hold on its descriptor, so the engine releases its hold before it closes and finds sockets their owner closed by asking the socket (a disposed socket does not report `IsClosed` while the engine holds it); disposing a stream that owns its socket must leave the socket closed when the dispose returns, because the proxy sets an abortive-close option right after and on a socket still open that turned orderly closes into resets (16 integration tests failed on the first flag-on run for this reason and for the missing write backpressure, and all passed after the two fixes).

#### Gates

| Gate | Result |
| --- | --- |
| `Titanium.Net.Uring.Tests` on linuxmini | 14 tests: 13 passed, 1 skipped (the non-Linux case); the Linux engine tests ran, they did not skip |
| `Titanium.Web.Proxy.UnitTests`, Windows, Release, `TestCategory!=Slow&TestCategory!=Perf`, flag off | 3,386 passed, 0 failed, 29 skipped |
| `Titanium.Web.Proxy.UnitTests`, linuxmini | 12 failures in both flag states, identical lists (system-proxy, sudo, mac-service and Firefox-profile tests that need a desktop); not run on the pre-spike tree |
| `Titanium.Web.Proxy.IntegrationTests` (includes the H2 and H3 proxy tests), linuxmini, flag off | 1,619 passed, 10 failed, 11 skipped |
| Same, flag on | 1,618 passed, 11 failed, 11 skipped: the same 10, plus `LiteRequest_IsCountedOnce_AndTheActiveGaugeReturns`, which passed 3 of 3 alone with the flag on and 3 of 3 with it off (order-dependent counter) |
| The 10 shared failures on the pre-spike tree at `18d902df4` (`~/work/twp`) | all 10 fail there too: pre-existing on this box (CONNECT-UDP and UDP-associate tests, H2 bridge and preface tests that hit "no application protocol", the plain-HTTP upstream-proxy auth test, `StopAsync_DrainsActiveSessions_AndClearsServerConnectionCount`) |

The first integration run on linuxmini failed 1,024 tests with "the configured user limit (128) on the number of inotify instances has been reached"; that is the box's inotify limit, not the engine. The reruns set `DOTNET_USE_POLLING_FILE_WATCHER=1` instead of changing a system setting.

#### The paired A/B

6 pairs, alternated (A then B, B then A), 20 s measure after 5 s warm-up, `COUNTERS=0` (RPS, p99, RSS, TCP segments) through `tools/managed-stack/part-c-ab.sh` and `part-c-analyze.py`. A is the unchanged product, B is the same binary with `TITANIUM_URING=1`.

| Metric | A (portable sockets) | B (ring engine) | Paired delta, 95% interval |
| --- | ---: | ---: | --- |
| RPS (median) | 118,180 | 121,736 | **+2.16%, [+0.14, +4.19]** |
| CPU per request, us | 40.49 | 44.77 | **+10.41%, [+8.96, +11.85]** (worse) |
| p99, ms | 0.860 | 0.845 | -2.31%, [-4.04, -0.59] (better) |
| RSS, MB | 124.6 | 132.6 | **+5.96%, [+5.39, +6.54]** (worse) |
| OutSegs per request | 4.000 | 3.999 | -0.01%, [-0.02, +0.01] |
| errors | 0 | 0 | |

Pair RPS (A, B): (118,271, 122,634), (119,110, 119,221), (117,630, 117,411), (118,089, 121,882), (120,219, 122,297), (116,408, 121,590). Three pairs gained 3 to 4.5%, one 1.7%, one was flat and one lost 0.2%. On the first five pairs alone the interval was [-0.48, +3.89], so the RPS result only clears the bar with the sixth pair.

5 more pairs under `perf stat` on the proxy tree (`COUNTERS=1`; the tracepoints cost time, so RPS comes from the table above):

| Metric | A | B | Paired delta, 95% interval |
| --- | ---: | ---: | --- |
| `sendto` per request | 1.993 | 0.000 | -100% |
| `recvfrom` per request | 3.974 | 0.000 | -100% |
| `epoll_wait` per request | 0.639 | 0.000 | -100% |
| all system calls per request | 10.139 | 8.296 | **-18.80%, [-23.33, -14.26]** |
| RPS under the tracepoints | 111,752 | 110,865 | -0.33%, [-2.11, +1.45] |
| CPU per request, us | 47.92 | 51.91 | +9.09%, [+5.76, +12.42] |
| RSS, MB | 122.2 | 134.9 | +9.27%, [+6.09, +12.45] |

The `sendto`, `recvfrom` and `epoll_wait` calls all move into the ring, and the rings add 4.76 other calls per request (`io_uring_enter` for submit and wait, and whatever else the loops and their wake-ups issue; the split past `io_uring_enter` was not captured), so the net is 1.84 fewer system calls per request, an 18.8% cut. The packet count, the TCP work and the kernel's handling of each receive are unchanged: the receives still happen (Part B), they are just made by the kernel from inside the ring.

Against the native peer in the same session, 5 paired alternated runs of the unchanged managed arm: 118,737 against 143,516 RPS, managed over peer **0.825** (mean of the pair ratios 0.829, 95% interval [0.809, 0.849]), CPU per request 40.5 against 33.0 us, p99 0.86 against 0.94 ms, RSS 125 against 187 MB, OutSegs per request 3.998 against 4.022, zero errors. The engine's +2.2% would move that ratio to about 0.84, which is inside the part-to-part spread (Part C 0.831, Part D 0.807); the peer gap is still open.

#### Did the ~10% ceiling hold

No. The estimate counted every system call as removable, and about 10 per request is where the 10% came from. What the ring removed was 18.8% of them, so the share of CPU it could reach was about 1.9% (18.8% of the 10% syscall entry and exit slice), and the measured RPS gain, +2.2%, is the size of that bound. The "a few percent" half of the up-front expectation held; the "about 10%" half did not, because the work that replaces the calls (ring threads, staging under a lock, a thread-pool hop for each completion because continuations run asynchronously, the copy into the send slab) costs more than the 1.9% it saves: CPU per request rose 10.4% and RSS 6.0%. The profile was not re-captured under the engine; the conclusion rests on the call counts and the CPU-per-request delta.

#### Decision: reverted

The keep bar needs all of its conditions. RPS passed narrowly (+2.16%, interval [+0.14, +4.19]; the first five pairs alone did not clear zero), p99 passed, errors were zero, and the system-call count fell. **RSS failed (+6.0% with the interval nowhere near zero), and CPU per request, which the plan treats as the cost to watch, rose 10.4%.** A change that buys 2% of throughput with 10% more CPU per request and 8 MB more resident memory per process, plus an engine, a thread per ring and a locked-memory dependency, is not kept. The sub-plan allows one ring design and no second, so none was tried: smaller slabs, a completion path that does not hop to the pool, and zero-copy send are all variants of the same engine. The code is in history at `03048f8c7` with its tests.

Part E ends the sub-plan. **The peer gap (about 0.825 of the peer's RPS, 40.5 against 33.0 us of CPU per request) is still open.** What remains is the kernel's per-request TCP and netfilter work, the same on every arm, plus roughly four receives per request that Part B showed cannot be removed from Titanium code.

Raw files: `~/p11-E` on linuxmini (`ab1/` paired RPS run, `ab2/` the `perf stat` run, `ab3/` the managed-against-peer run, `gate-*.log` for the test runs, `gate-base.log` for the pre-spike tree). The scratch tree `~/p11-E/twp` was a copy of `~/work/twp` plus the spike and never committed or pushed from there.

### linuxmini bulk: the counts challenge

Measurement only. No product code, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` change. Question: F3 concluded that on linuxmini **no single cost clears twice the 3% bar**, and that conclusion was reached from a CPU profile. The Windows defect of `6298e5280` was invisible in CPU time and obvious in the datagram count, 72.4 against 56.8 per transfer. This section puts the same lens on linuxmini: four counts, both arms, one session, so F3's conclusion is either confirmed by counts or replaced by a named cost.

**Method.** Tree `cb282f022`, linuxmini (Ubuntu 26.04.1 LTS, kernel `7.0.0-44-generic`, 12 logical processors, .NET 10.0.15 on SDK 10.0.404), Release apphost built in a separate clean detached worktree at `~/work/count-anvil-7011` and never in the shared `~/work/twp`, which carries other uncommitted work and was not touched. `$HOME/.dotnet` on `PATH` and in `DOTNET_ROOT`, governor `powersave` read before and after every run and never changed, `perf_event_paranoid` -1 read and never changed, `libmsquic` 2.6.4 at `/usr/lib/x86_64-linux-gnu` on `LD_LIBRARY_PATH`, `TITANIUM_QUIC_PLATFORM_LISTENER=1` for the platform arm, `TITANIUM_MANAGED_AESGCM` and `TITANIUM_UDP_OFFLOAD` unset so each arm carries its shipped default, loopback ephemeral ports only, no soak and no 10k sample. The cell is `probe quic-cell` (the fixed `Bulk64KiB` shape: 16 back-to-back 64 KiB transfers on one warm connection), 10 s and 20 warm-up operations per window, three windows per arm, the arms alternated. Instrument: `perf stat` on the five syscall tracepoints, attached by PID for the measured window only, and a loopback pcap with the snapshot cut to 96 bytes. Three instrument notes are load-bearing. **First**, the system-wide UDP counter and a plain `tcpdump` both report GSO super-packets on loopback (one skb carrying a run of datagrams), so neither is a datagram count: the counter read `13.8` per transfer where the wire held `53.5`. The wire figure here is the sum of `ceil(udp_len / segment)` over the packets, with the segment taken as each arm's own full-size datagram. **Second**, `strace -f` halves each call and strace's ptrace stop changed the process's own behaviour (it dropped the ACK-only rate from 5.5 to 3.1 per transfer), so the syscall rows come from `perf stat` tracepoints, whose counting is a ring-buffer record per call, and the managed arm's own `send-syscalls` counter is printed beside them as a check: the two agree to 0.1 per transfer. **Third**, another tenant's RPS benchmark and a build server were running on the box throughout (load average 1 to 10), and the governor was seen at `performance` in one gap between runs. Counts are immune to that; wall time is not, so no wall time is claimed from this session, only counts, and the per-transfer µs printed below is labelled as the session's own and not compared across sections.

**The four counts, side by side** (per 64 KiB transfer; three windows per arm; the mean of the three and the full range, because the platform arm is not stable window to window):

| Count | Managed | Platform | Platform / managed | The three windows |
| --- | ---: | ---: | ---: | --- |
| **1. Datagrams per transfer** (wire, GSO decomposed) | **54.05** | **54.42** | **1.007** | managed 54.08, 54.00, 54.07; platform 55.59, 56.21, 51.46 |
|   of which ACK-only (under 100 B) | 5.94 | 6.43 | 1.08 | managed 5.97, 5.89, 5.96; platform 7.59, 8.21, 3.49 |
| **2. Bytes per datagram** (wire) | **1,253.2** | **1,247.5** | **0.996** | managed 1252.6, 1254.4, 1252.7; platform 1220.8, 1207.7, 1314.0 |
|   exactly-full datagrams per transfer | 40.11 at 1476 B | 40.00 at 1472 B | 0.997 | managed 40.11, 40.11, 40.11; platform 40.00, 40.00, 39.97 |
| **3. Syscalls per transfer** (`perf stat` tracepoints) | | | | |
|   `sendmsg` | 5.30 | 12.69 | 2.39 | managed 5.31, 5.32, 5.28; platform 11.54, 15.00, 11.52 |
|   `sendmmsg` | 8.22 | 0.00 | — | managed 8.22, 8.22, 8.22 |
|   **send calls, total** | **13.52** | **12.69** | **0.938** | managed 13.53, 13.54, 13.50; platform 11.54, 15.00, 11.52 |
|   `recvmsg` | 16.05 | 0.00 | — | managed 16.09, 16.12, 15.94; platform 0.00, 0.00, 0.00 |
|   `recvmmsg` | 12.39 | 22.48 | 1.81 | managed 12.42, 12.42, 12.33; platform 21.31, 25.21, 20.91 |
|   **receive calls, total** | **28.44** | **22.48** | **0.790** | managed 28.51, 28.55, 28.28; platform 21.31, 25.21, 20.91 |
|   `epoll_wait` | 13.08 | 13.47 | 1.03 | managed 13.21, 13.09, 12.95; platform 11.70, 17.33, 11.37 |
| **4. Probe-reported shape** (completeness against F3) | | | | |
|   thread-pool items per transfer | 31.7 | 13.6 | 0.43 | managed 31.8, 31.6, 31.7; platform 14.8, 15.4, 10.7 |
|   listener wakes per transfer | 2.3 | not reported on the platform arm | — | managed 2.3, 2.3, 2.3 |
|   bytes allocated per transfer, all threads | 66,290 | 67,386 | 1.017 | managed 66,289, 66,288, 66,292; platform 67,640, 67,762, 66,757 |

The arithmetic, so every division is checkable. Managed wire pass, 70,432 transfers: 54.08 datagrams, 5.97 ACK-only, 1,252.6 bytes per datagram, 40.11 full size, 67,745 bytes per transfer; 70,448 transfers: 54.00, 5.89, 1,254.4, 40.11, 67,739; 70,400 transfers: 54.07, 5.96, 1,252.7, 40.11, 67,739. Platform wire pass, 84,032 transfers: 55.59, 7.59, 1,220.8, 40.00, 67,860; 83,168: 56.21, 8.21, 1,207.7, 40.00, 67,887; 68,384: 51.46, 3.49, 1,314.0, 39.97, 67,625. The syscall rows divide the perf window: managed 378,175 `sendmsg` and 585,991 `sendmmsg` and 1,146,778 `recvmsg` and 885,576 `recvmmsg` and 941,749 `epoll_wait` over 71,280 transfers; 378,560 / 584,492 / 1,147,036 / 883,679 / 931,125 over 71,136; 393,715 / 612,187 / 1,188,011 / 919,001 / 964,583 over 74,512. Platform 819,533 `sendmsg`, 0 `sendmmsg`, 5 `recvmsg`, 1,513,588 `recvmmsg`, 831,442 `epoll_wait` over 71,040 transfers; 1,252,488 / 0 / 5 / 2,104,694 / 1,446,554 over 83,488; 818,286 / 0 / 5 / 1,486,119 / 808,189 over 71,056.

Two instrument checks. The system-wide UDP counter in the probe reads 14.3, 14.2, 14.3 on the managed arm and 15.6, 16.2, 11.5 on the platform arm, which is **one packet per send call** and not a datagram count: it matches the wire's packet count (14.27, 14.21, 14.30 managed; 15.59, 16.21, 11.49 platform) to two decimals, while the logical datagram count behind those packets is 54. The managed arm's own `send-syscalls` counter reads 13.9, 13.8, 13.9 against the tracepoints' 13.53, 13.54, 13.50, a 0.4 gap that is the last partial batch of the window.

**What differs by more than 10%, and what does not.**

- **Datagrams per transfer: equal.** 54.05 against 54.42 is 0.7%, and the ACK-only split, 5.94 against 6.43, is inside 10% as well though the platform's own spread (3.49 to 8.21) is wide. This is the count that found the Windows defect, and on linuxmini it is clean: neither arm puts an extra datagram on the wire.
- **Bytes per datagram: equal, and both arms are at the path ceiling.** 1,253 against 1,248 is 0.4%, and the wire decomposes into exactly-full datagrams at **1476 bytes on the managed arm** and **1472 on the platform arm**, 40.11 and 40.00 of them per transfer, with the remainder of the 54 made up of run tails and ACK-only datagrams. A separate capture with segmentation off shows the same two sizes directly (1476 B x604,798 and 1022 B tails on managed; 1472 B x822,400 and 1060 B tails on platform). **The path-MTU search works on Linux on both arms.** `UdpSocketTransport.PathProbeLimit` returns `ProbeCeiling` (1476) on Linux when `UdpOffloadBatch.IsEnabled`, `QuicConnectionSession.AdvancePathMtu` opens the search after 32 KiB of acknowledged data, `QuicPathMtu.BeginProbe` bisects, and `QuicLinuxWireTests.ALiveConnectionRaisesItsDatagramSizeToTheCapWhereTheOffloadIsOn` asserts that both ends reach 1476. The measurement shows the assertion is met under the shipped default, so **there is no `6298e5280`-class defect on Linux**: this is the ceiling the search reaches, not merely a code path that exists.
- **Send calls: equal.** 13.52 against 12.69 is 0.938, inside 10% on the mean. The shape differs and is worth recording: the managed arm makes 8.22 `sendmmsg` calls that carry about 4 datagrams each plus 5.30 `sendmsg` for the ACK-only datagrams, where the platform makes 12.69 `sendmsg` and never batches. Because the platform's own send count ranges 11.54 to 15.00 across windows, this row is the mean of three windows and not a paired comparison.
- **Receive calls: differ by 26.5%, and this is the one count outside the bar.** 28.44 managed against 22.48 platform, 5.96 more calls per transfer. The difference survives the most hostile pairing the windows allow: the managed arm's lowest window (28.28) against the platform's highest (25.21) is still 1.12, so the 10% bar is cleared whichever windows are compared, not only on the means. The whole difference is in the form of the calls: the managed arm makes **16.05 `recvmsg` plus 12.39 `recvmmsg`**, the platform makes **0 `recvmsg` and 22.48 `recvmmsg`**. An strace pass attributed the managed `recvmsg` calls by socket and flags: 48,080 calls in total, of which **10,118 (21.0%) are one-byte `MSG_PEEK` probes** and 37,962 (79.0%) are single-datagram reads, with the 44,288 `recvmmsg` drains separate; every peek is on the listener socket and the single reads are on both the listener and the client socket. The peek is `UdpSocketTransport.WaitCoalescedAsync`, the readiness probe that exists because a socket with `UDP_GRO` on cannot be read for a batch without first knowing that a batch is there; the single read is the listener's first datagram of a wake, which `ManagedQuicListener` takes with a plain `ReceiveFromAsync` before draining up to 32 more with `ReceiveQueued`. The managed wake shape is therefore `epoll_wait` → `recvmsg` (peek) → `recvmsg` (first datagram) → `recvmmsg` (1 to 32), against the platform's `epoll_wait` → `recvmmsg` (1 to 28).
- **Thread-pool items: 2.3x** (31.7 against 13.6, ratio 0.43). Not one of the three bars, recorded for completeness against F3: every batch completion and every reader wake goes through the pool rather than onto a native thread. Allocation is at parity (1.017).

**The candidate, and what it is worth.** The count names one mechanism: **the managed listener spends about 6 receive calls per transfer more than the batched path, because a wake costs a peek, then a single-datagram read, then a drain, where the platform spends one `recvmmsg`.** The fix is to make the listener's first read of a wake the batch read: issue one `recvmmsg` that returns whatever is queued, including a single datagram, and drop the `MSG_PEEK` readiness probe, so a wake costs one receive call instead of three. That is `UdpSocketTransport.ReceiveAsync`/`WaitCoalescedAsync` and the `backlog` branch of `ManagedQuicListener`, and it is smaller than the receive-path redesign F5 already owns.

**Expected gain from that count alone: 0.7 to 2.2 µs per transfer, about 0.5 to 1.5% of the 142.0 µs per-transfer time in this session**, midpoint about 1.2 µs (0.8%). Arithmetic: 5.96 calls per transfer × 110 to 370 ns per receive call = 0.66 to 2.20 µs. The per-call cost is measured, not assumed: `tools/managed-stack/rxcost.c` drains 400,000 datagrams over loopback and the marginal cost is the difference between modes, run alternately three times — `recvmmsg` alone 3.434 to 3.442 µs per datagram, `recvmmsg` plus a ready one-byte peek 3.449 to 3.453, a peek that finds nothing 3.482 to 3.491, and one `recvmsg` per datagram 3.534 to 3.542. Divided by the calls each mode adds per datagram, a ready peek costs about 110 to 120 ns, an empty-socket peek about 370 ns, and a single read instead of a share of a batch about 100 ns. **This is below the 12 µs bar and far below twice the bar (24 µs), so the candidate would not clear F3's keep rule on its own estimated gain**, and it is recorded as **awaiting the user's decision** rather than started.

**Conclusion, stated plainly.** **F3's "no dominant frame" conclusion does not stand as written, and the reason is not the one the Windows defect would predict.** One count does differ by more than 10%: receive syscalls, 28.44 managed against 22.48 platform, a 26.5% excess, with a named mechanism in the code and a proposed fix. But the counts also show, positively, that the Windows defect class is absent on linuxmini: **datagrams per transfer are equal within 0.7%**, **bytes per datagram are equal within 0.4% on both arms at the path ceiling**, and **send calls are equal within 10%**. So there is no datagram inflation on Linux to find, and the one surviving difference is small in time: 0.5 to 1.5% of the session's per-transfer wall by the measured per-call cost, against the 3% bar and the 48 µs the cell actually shows. The honest reading is that F3 was right about magnitude and imprecise about cause: the managed bulk gap on linuxmini is not one frame of CPU, and it is not datagram inflation either; it is about six extra receive system calls per transfer, worth about a microsecond, and the rest of the gap is still unattributed by counts exactly as it was by CPU. **A candidate is proposed and is awaiting the user's decision; it was not implemented and no product code changed in this unit.**

Limits: the platform arm is not stable window to window (receive calls 20.91 to 25.21, send calls 11.54 to 15.00, ACK-only 3.49 to 8.21), so every platform figure is the mean of three windows; the receive and send comparisons are therefore mean-against-mean, not paired per window; the box ran another tenant's RPS benchmark and a build server throughout (load average 1 to 10) and the governor was observed at `performance` once between runs, so no absolute wall time is claimed and the per-transfer µs quoted is this session's own; the managed receive split (peek against single read) comes from an strace pass that perturbs batching, so only the 21-to-79 ratio of that split is used and not its rates; the per-call costs come from a loopback harness, not from inside the QUIC path, so they bound the gain rather than predict it; and no frame-level profile inside the receive calls was taken.

#### The receive-call candidate, tried and reverted (datapath, fingerprint-neutral)

Question: the record above names one count outside the 10% bar, receive calls, 28.44 managed against 22.48 platform per 64 KiB transfer, and proposed one change for it. Does that change, or the closest change the code allows, take the receive calls down, and does the bulk time move by the 3% keep bar? The change is **datapath, fingerprint-neutral** by intent: no ACK policy, datagram size, path-MTU search or wire behaviour is edited, `TITANIUM_UDP_OFFLOAD=0` is untouched, and `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` and `OperationsPerInvoke` are untouched. **The count improvement alone does not satisfy the keep rule.** The rule restated by the user is: keep when the bulk time improves by at least 3%, otherwise revert with its own revert commit and record the numbers. The estimate was 0.5 to 1.5%, so if the time did not clear 3% across repeated runs the change would be reverted even though the count fell. The goalposts did not move.

**Method.** Tree `40af2028a` (the source tree is identical to `cb282f022`; only documents were added since), linuxmini (Ubuntu 26.04.1 LTS, kernel `7.0.0-44-generic`, .NET 10.0.15 on SDK 10.0.404), two Release apphosts built from clean `git archive` copies under `~/work` (`recv-base` at `40af2028a`, `recv-cand` with the candidate file on top), never in the shared `~/work/twp`, which was not touched. **Governor: `scaling_governor` was set to `performance` on all 12 CPUs for the measurement (the shared box was `powersave` on all 12 before), and restored to `powersave` on all 12 afterwards; `perf_event_paranoid` stayed -1 and nothing else on the machine changed.** The reason is the rule of this unit: the expected effect is below 5%, and a 12% drift on `powersave` makes such a decision meaningless. Counts come from the same method as the challenge: `probe quic-cell` (the fixed `Bulk64KiB` shape), 8 s windows, 20 warm-up operations, `perf stat -p` on the five syscall tracepoints attached for the measured window only, and a loopback pcap cut to 96 bytes with each packet decomposed by `ceil(udp_len / segment)` (segment 1476 managed, 1472 platform). Three windows per arm, alternated base, candidate, platform. Time comes from six rounds, each a `probe quic-cell managed 8 20 0` and a `probe quic-loop managed bulk 8 200` per arm, the arm order alternated each round. Load average on the box read 3 to 6 during the runs, which is the probes' own six busy threads; counts are immune to it and time is paired inside each round.

**What the code does on this cell, measured before anything was changed.** Receive syscalls attributed per socket and per flag with `perf record` on `sys_enter` and `sys_exit` of `recvmsg` and `recvmmsg` (no ptrace stop, so no change to batching), 11,584 transfers:

| Socket | Call | Per transfer | of which returned data | of which `EAGAIN` |
| --- | --- | ---: | ---: | ---: |
| Listener | `recvmmsg` | 10.17 | 7.52 | 2.65 |
| Listener | `recvmsg` with `MSG_PEEK` (the readiness wait) | 3.88 | 2.67 | 1.21 |
| Client | plain `recvmsg` (ACK datagrams, never coalesced) | 6.64 | 3.84 | 2.80 |
| Listener | plain `recvmsg` | 0.00 | | |

The listener's calls form one shape. A cycle begins at each peek and reads `P+ M+ M+ ... Mx` (peek found data, then several batch reads that returned data, then one that returned nothing), or is a lone `Px` (peek found nothing, then `epoll_wait`): 44,895 cycles, 31.2% a lone `Px`, 19.8% `P+ M+ Mx`, 17.1% `P+ M+ M+ Mx`, 12.7% with three productive reads, the rest longer. **There is no cycle in which a peek found data and the batch read after it found none**, in 44,895 cycles. The premise that the listener wakes, peeks, and finds nothing is not what the code does: a peek that succeeds is always followed by a batch read that returns data. **The single-datagram reads in the earlier strace split are on the client socket** (an ACK datagram per wake, `recvmsg` then `epoll_wait` then `recvmsg`), not on the listener, which has no plain `recvmsg` once the coalescing read has started (after 16 full-size datagrams). On the platform arm in the same kind of window the listener-side socket made 7.88 `recvmmsg` calls (6.36 with data, 1.52 `EAGAIN`) and the client-side socket 5.87 (about 3.7 with data, 2.2 `EAGAIN`), so the client side is level and the whole gap is the listener: managed 14.05 against about 7.9, of which 3.88 are peeks the platform does not have.

**Why the peek cannot simply be dropped.** The wait for a wake has to be something the .NET socket can await, and an await always runs the operation once before it registers with epoll. A zero-byte `ReceiveAsync` does not avoid that: a test program on linuxmini (no edits to the tree) showed it behaves as a correct readiness wait on a UDP socket (it waits on an empty socket, it is ready while a datagram is queued, it does not report readiness after the datagram was taken by a native `recv`), and `strace` of the same program showed that it issues the same one-byte `recvmsg(MSG_PEEK)`. So the readiness wait costs one speculative call, then `epoll_wait`, then one more call, per wake; replacing the peek with a zero-byte read saves nothing, and a wait with no system call needs a thread that blocks in the native layer, which is the receive-thread design this branch has already tried and withdrawn.

**Two candidates were built and counted.**

1. **Stop the drain at a short read** (a `recvmmsg` that returns fewer messages than asked proves the kernel found the socket empty, so skip the probe that would follow it). Receive calls fell from 27.75 to 24.41, but this ends the listener's batch at every read, so it **moved the wire**: send calls 13.4 to 15.7, ACK-only datagrams 5.8 to 7.9 per transfer, datagrams 53.96 to 56.05, bytes per datagram 1,255 to 1,210, and the cell read 165.0 against 135.6 µs in the same session (one window each, `powersave`). The end-of-drain probe is what lets one ACK cover a whole run; it is load-bearing for the ACK count and is not removed. Not a candidate, discarded before commit.
2. **The kept-in-shape change, commit `bc4f6db20`** (reverted by `18b91316b`): the end-of-drain probe stays as it is, so the batch boundaries do not change, and when that probe found the socket empty, the next receive tries one `recvmmsg` before it posts the readiness peek. A data-bearing read saves the peek; an empty one costs one extra read before the peek that would have happened anyway. It is a one-flag change in `UdpSocketTransport` (`ReceiveAsync` and `ReceiveQueuedCoalesced`), no native call outside `Titanium.Quic.UdpOffload`, no `Task.Run`, `Thread.Sleep`, `Channel` or `Pipe`, and GRO and the batch cut are untouched.

**The counts, per 64 KiB transfer, `performance` governor, three alternated windows per arm, mean of the three.**

| Count | Managed before (`40af2028a`) | Managed after (`bc4f6db20`) | Platform, same session |
| --- | ---: | ---: | ---: |
| **`recvmsg`** | **15.60** (15.59, 15.55, 15.66) | **13.19** (13.18, 13.25, 13.14) | 0.00 |
| **`recvmmsg`** | **12.20** (12.17, 12.20, 12.24) | **14.13** (14.13, 14.16, 14.09) | 20.90 (24.36, 22.09, 16.24) |
| **Receive calls, total** | **27.81** (27.77, 27.75, 27.90) | **27.33** (27.32, 27.42, 27.24) | **20.90** |
| Send calls, total | 13.39 | 13.72 | 12.18 (14.64, 11.74, 10.15) |
| **Datagrams per transfer** (wire, GSO decomposed) | **53.97** (53.95, 53.95, 54.02) | **54.30** (54.34, 54.22, 54.34) | 54.55 (51.85, 56.03, 55.76) |
| **Bytes per datagram** (wire) | **1,254.4** | **1,247.6** | 1,244.3 |
|   of which ACK-only datagrams | 5.88 (5.85, 5.86, 5.92) | 6.18 (6.23, 6.10, 6.22) | 6.55 (3.87, 8.03, 7.76) |

The first reading is that the candidate **did not close the count**: 27.81 to 27.33 is 0.48 calls, 8% of the 5.96 the record put on the table, not the 5.96. The `recvmsg` and `recvmmsg` rows trade (the peek calls fell by 2.41 and the batch reads rose by 1.93), which is the saved peek against the extra read, and the net is 0.48. In the earlier single `powersave` window the same change read 27.75 to 26.65, so the 0.48 to 1.1 range is the honest size. The second reading is that **the wire moved slightly and consistently**: 53.97 to 54.30 datagrams (+0.6%), ACK-only 5.88 to 6.18 (+0.30), send calls 13.39 to 13.72 (+0.33), in every one of three windows each way. That is inside the platform arm's own window-to-window spread (3.87 to 8.03 ACK-only), and datagram size stayed at the path ceiling, but it is not "nothing moved": an ACK is emitted where a batch ends, and answering a read a little sooner ends a few batches sooner. The platform's receive count in this session was 24.36, 22.09 and 16.24 (the record had 22.48, three windows 20.91 to 25.21), so the platform figure is itself unstable and a gap quoted against it is a gap against a moving mean.

**The time, six alternated rounds, `performance` governor.**

| Round (order) | Cell base | Cell candidate | Loop base | Loop candidate |
| --- | ---: | ---: | ---: | ---: |
| 1 (base first) | 132.8 | 133.0 | 138.1 | 138.9 |
| 2 (candidate first) | 132.3 | 131.3 | 137.2 | 137.7 |
| 3 (base first) | 136.1 | 135.8 | 135.5 | 136.6 |
| 4 (candidate first) | 134.8 | 134.1 | 140.2 | 134.6 |
| 5 (base first) | 137.8 | 136.0 | 139.6 | 138.7 |
| 6 (candidate first) | 137.8 | 136.3 | 138.5 | 134.1 |
| **Mean** | **135.27** | **134.42** | **138.18** | **136.77** |

Cell columns are `quic-cell` µs per transfer (the fixed bulk cell); loop columns are `quic-loop managed bulk` µs per operation. The cell operation medians read 129.68 and 128.93 µs. **Arithmetic.** Cell: 135.27 - 134.42 = 0.85 µs, 0.85 / 135.27 = 0.63%. Loop: 138.18 - 136.77 = 1.41 µs, 1.41 / 138.18 = 1.02%. The paired per-round cell differences are +0.2, -1.0, -0.3, -0.7, -1.8, -1.5 µs, and the loop differences +0.8, +0.5, +1.1, -5.6, -0.9, -4.4 µs; the largest single-round gain on the cell is 1.8 / 137.8 = 1.3%. The keep bar is 3% of 135.27 µs, **4.06 µs**; the best round delivers 1.8 µs, and the mean delivers 0.85 µs. That is inside the 0.7 to 2.2 µs (0.5 to 1.5%) that the record estimated for the count alone, so the estimate held, and the candidate is not distinguishable from noise at the sign level in the loop and not near the bar in the cell.

**Decision: reverted.** 0.63% on the fixed bulk cell and 1.02% on the loop are below the 3% rule, so the candidate was reverted with its own revert commit `18b91316b`, as the rule says, **even though the receive count fell** and even though the count is the thing the unit set out to land. The count did not fall far enough to matter either, because the listener's remaining excess is not a wake that makes no progress: it is the per-wake cost of waiting through the .NET socket (a speculative peek, `epoll_wait`, a second peek) that the platform's native loop does not pay, plus an end-of-drain probe that the ACK count depends on. **What this changes in the record above:** the candidate described there ("drop the `MSG_PEEK` readiness probe, so a wake costs one receive call instead of three") is not available on this API, the strace split of 21 to 79 attributes the singles to the wrong socket, and the 5.96 extra calls per transfer stay open as a property of the awaited readiness wait, not as a defect with a one-line fix. No product code changed in the final tree; the diff of this unit against `40af2028a` in `src` is empty.

Limits: counts are three windows per arm of 8 s, so a difference under about 0.1 calls is not claimed; the time is six paired rounds on a box whose load average read 3 to 6 from the probes themselves; the first candidate (stop the drain at a short read) was measured in one `powersave` window and is quoted only for its direction, which is large (+2.3 send calls, +2.1 ACK-only datagrams); the candidate was not run through the test gates, because it was reverted and the final tree's source equals `40af2028a`, whose gates are recorded elsewhere, and the gates were run again on the final tree; the platform arm's counts moved from 16.24 to 24.36 within this session.

### Phase G: the AEAD call count (G1a)

Measurement only. No product behaviour, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` change, no datagram, size, MTU or ACK change. The 24.3 µs ceiling was (108 − 40) × 0.358, and the 108-against-40 split was inferred by dividing F3's total AEAD time by an isolated micro-benchmark. This section replaces that inference with a count of seal calls and open calls.

**Method.** Tree `c620e53a1`, linuxmini (Ubuntu 26.04.1 LTS, kernel `7.0.0-44-generic`, 12 logical processors, .NET 10.0.15 on SDK 10.0.404), Release build in a detached worktree at `~/work/g1a-aead`, never in the shared `~/work/twp`. `libmsquic` 2.6.4 from `/usr/lib/x86_64-linux-gnu`, `TITANIUM_QUIC_PLATFORM_LISTENER=1` on the platform arm only, `TITANIUM_MANAGED_AESGCM` and `TITANIUM_UDP_OFFLOAD` unset. The cell is `probe quic-cell`, the fixed bulk shape (16 back-to-back 64 KiB transfers), 8 s measured and 20 warm-up operations, three windows per arm, arms alternated, loopback ephemeral ports, no soak. **Governor:** at the start of the timing script all 12 CPUs were already `performance` (load average 28.3, another tenant); `scaling_governor` was set to `performance` for the windows and restored to `powersave` on all 12 afterwards. `perf_event_paranoid` was -1 before and after and was not written. Tracefs is not world-readable, so the syscall counts used `sudo -n perf stat` on `syscalls:sys_enter_recvmsg` and `syscalls:sys_enter_recvmmsg`, attached for the pause and the measured window; tracefs was not remounted.

**Where the counters are.** Managed seals and opens are the cipher calls in `QuicPacketProtector.Seal` and `QuicPacketProtector.Decrypt` (`QuicManagedAesGcm.Encrypt`/`Decrypt`, or `AesGcm` when that is the protector's cipher). A probe-only counter on `QuicPathCounters`, off unless the probe sets `Enabled`, increments once per call and adds `Stopwatch` ticks around that call only. `probe quic-cell` turns it on for the managed arm and prints `aead-seals`, `aead-opens` and `aead-us`. It is not a shipping metric. The same window's OpenSSL hook on the managed arm stayed at 0, which matches `probe gcm-micro` printing `policy-enabled=True` and `QuicManagedAesGcm`: the packet AEAD did not enter libcrypto. Platform seals and opens are not that counter. They are an `LD_PRELOAD` on `EVP_EncryptInit_ex` and `EVP_DecryptInit_ex` that counts a call whose cipher argument is null, and times from that init through `EVP_EncryptFinal_ex` or `EVP_DecryptFinal_ex`. That is the body of msquic `CxPlatEncrypt` and `CxPlatDecrypt` in `crypt_openssl.c` (one IV reset on a context that already exists, then the AAD update, the payload update, and the final). The tag copy after final (`EVP_CIPHER_CTX_get_params`) is outside the timer. The hook was not loaded with `stdbuf`, because `stdbuf` replaces `LD_PRELOAD`.

**Seal and open counts, and AEAD time, per 64 KiB transfer** (mean of three windows; both ends of the connection are in the one process, so a seal here is every packet either end sealed):

| | Managed | Platform | The three windows |
| --- | ---: | ---: | --- |
| **Seals** | **53.61** | **52.67** | managed 53.48, 53.69, 53.65; platform 50.11, 54.33, 53.57 |
| **Opens** | **53.61** | **52.67** | managed 53.48, 53.69, 53.65; platform 50.11, 54.33, 53.57 |
| **AEAD calls, total** | **107.21** | **105.34** | |
| **AEAD µs per transfer** (sum of the calls, all threads) | **52.84** | **30.44** | managed 56.31, 51.37, 50.83; platform 31.86, 31.14, 28.33 |
| **µs per call** | **0.493** | **0.289** | |
| Plaintext bytes per seal or open | 1,235 | not taken | managed seal bytes 66,156, 66,183, 66,207 |

The arithmetic. Managed total calls 53.607 × 2 = 107.214, and 52.837 / 107.214 = 0.493 µs per call. Platform (50.1055 + 54.3288 + 53.5678) / 3 = 52.667 seals and 52.668 opens, 105.335 calls; the per-window totals 15.108 + 16.754, 13.911 + 17.226 and 13.104 + 15.227 µs average 30.443, and 30.443 / 105.335 = 0.289 µs per call. The count gap is 107.214 − 105.335 = **1.88 calls per transfer**.

**Per-call cost against the micro-benchmark.** In this same session, still on `performance`, `probe gcm-micro` median decrypt was **0.367 µs managed** and **0.616 µs `AesGcm`** (passes 0.367/0.629, 0.367/0.616, 0.368/0.616), encrypt 0.379 and 0.606. The recorded 0.358 / 0.703 was a different session on `powersave`. The in-packet managed call, 0.493 µs on a 1,235-byte mean plaintext, is higher than that isolated 1,440-byte decrypt: per byte, 52.837 µs / (2 × 66,182) = 0.399 ns against 0.367 µs / 1,440 = 0.255 ns, about 1.6×. A call-count fix is priced at the in-packet rate, so those 1.88 calls are 1.88 × 0.493 = **0.93 µs**, not at 0.367 and not at 0.358.

**What the 0.367 µs contains.** `GcmMicroProbe` times `QuicManagedAesGcm.Decrypt` and `Encrypt` in a loop. `Decrypt` is the length checks, `Crypt` (the nonce copied into the counter block, GHASH of the 21-byte associated data, the counter-mode and GHASH of the 1,440 bytes, the tag), and `FixedTimeEquals`. `Create`, which expands the key and builds the GHASH powers, runs once before the timed loop and is not in the number. Neither is the packet path's `Nonce` (the packet number XOR into the IV), header protection, or framing. The exclusion does not hide a per-packet setup cost: `QuicPacketProtector` keeps one cipher for the life of the key, and in the platform window the non-null `EVP_EncryptInit_ex` count did not move (it was 14 before the window, from key setup, and 14 after). There is no per-call context term to subtract from 0.367, and none to multiply by 68. The 24.3 µs figure was 68 full cipher calls. It was not a context-setup ceiling.

**Why the platform is not at 40 calls.** It is not a multi-buffer AEAD. `CxPlatEncrypt` and `CxPlatDecrypt` take one IV, one associated-data span and one buffer, and each QUIC packet calls them once. The context is one `EVP_CIPHER_CTX` per key, built in `CxPlatKeyCreate` with `EVP_CipherInit_ex2` and then reused. What msquic does batch is header protection: `QUIC_PACKET_BUILDER.CipherBatch` and `CxPlatHpComputeMask(BatchSize)` fold several 16-byte samples into one AES-ECB `EVP_EncryptUpdate`. That is not an AEAD, it does not change the seal count, and copying it would not be a native call outside `Titanium.Quic.UdpOffload`. The "~40 operations" figure is what you get by dividing F3's ~28 µs of `libcrypto` by the .NET `AesGcm` micro-benchmark (0.703 then, 0.616 here): 30.44 / 0.616 = 49, which is the same mistake. Dividing by the in-packet 0.289 µs gives 105, which is the count.

**`recvmsg` / `recvmmsg` per transfer**, same windows, `perf stat` tracepoints. The platform's 5 `recvmsg` calls are the whole window, every window, so the per-transfer figure is 0.00. macOS and Windows were not counted: this instrument is the Linux syscall tracepoint.

| | `recvmsg` | `recvmmsg` | The three windows |
| --- | ---: | ---: | --- |
| Managed | **15.82** | **11.95** | recvmsg 15.41, 16.11, 15.93; recvmmsg 11.63, 12.11, 12.12 |
| Platform | **0.00** | **21.14** | recvmsg 0.00015, 0.00011, 0.00010; recvmmsg 18.79, 23.13, 21.50 |

The 14.13 `recvmmsg` and 13.19 `recvmsg` pair was the reverted candidate `bc4f6db20`, not this tree. This tree is the revert, and the split sits with the pre-candidate reading (about 15.6 `recvmsg` and 12.2 `recvmmsg` managed, about 21 `recvmmsg` and 0 `recvmsg` platform).

**Verdict.** The 24.3 µs ceiling does not hold. It collapses to **about 1 µs** (1.88 calls × 0.493 µs in-packet, or 0.69 µs at this session's 0.367 µs micro-benchmark). Managed really does about 107 AEAD calls per transfer, which is the 54-and-54 the datagram count implied; the platform does about 105, not 40. The implied order is **G2, the thread-pool items, about 1.7 µs, then G3, the receive calls, about 1.2 µs**. On the plan's own arithmetic those two, without a call-count win, land near 0.82, and 0.98 stays out of reach. Nothing was designed and nothing was built. The summed AEAD time is still 52.8 µs against 30.4 µs, at the same call count, and the in-packet managed call is about 1.6× the micro-benchmark per byte; that gap is per-call cost with the context already reused, not a missing batch of calls.

Limits: the box load average was 19 to 28 during the windows, so the absolute microseconds are this session's and are not compared with F3's 40 µs as a regression; the counts do not depend on that load and the per-call comparison uses the `gcm-micro` run in the same session. The platform seal count moved from 50.11 to 54.33 across the three windows, so the platform mean is a mean, as in the counts challenge. The platform timer stops at `EVP_EncryptFinal_ex` and does not include the following tag-parameter read. The receive tracepoint window includes the 2 s idle pause before the measured 8 s; the pause does not add a visible per-transfer term (the platform `recvmsg` total is 5 in every window).

## E1 macOS: managed cipher and header protection

Measurement only. No product code changed, no benchmark cell, `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` changed, no test changed, `Titanium.Quic` was not touched, and the wire was not reopened: no datagram count, size, MTU or ACK frequency question is asked here. Two questions only — what the managed AES-GCM switch is worth on macOS, and what the x86-only header-protection block costs on Arm64. Both are answered from the same build so nothing here is a cross-build comparison.

**Method.** macmini, Apple M1 (8 cores), 16 GB, macOS 26.6.2 (25G83), Darwin 25.6.0, Arm64; .NET SDK 10.0.404, runtime 10.0.15, `Arm64 RyuJIT AdvSIMD`; libmsquic 2.6.4 from Homebrew through `/opt/homebrew/lib/libmsquic.dylib`, so the platform arm does TLS 1.3 record protection in OpenSSL 4. Tree `b4c133fb18` on `feat/managed-tls-quic-stack`, one Release build of `Titanium.Managed.Benchmarks`, used for every arm of both measurements. The cell is `probe quic-cell managed 8 20 0 0`: the fixed bulk shape, 16 back-to-back 64 KiB transfers on one warm connection, 8 s measured after 20 warm-up operations, per-transfer figures. Both peers in one process, loopback ephemeral ports, no soak, no 10k sample. Three windows per arm, arms alternated ABBA. **`DYLD_LIBRARY_PATH=/opt/homebrew/lib` was set on each launch and only on that launch**, the host was the native `~/.dotnet/dotnet` (never `/opt/homebrew/opt/dotnet@10/bin/dotnet`, which is a `/bin/bash` wrapper that SIP strips the variable from), `~/.zshrc` and `DOTNET_ROOT` were not changed, and nothing was installed. `TITANIUM_QUIC_PLATFORM_LISTENER` and `TITANIUM_UDP_OFFLOAD` were unset, and `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` was unset.

**`QuicListener.IsSupported` was verified true in the exact host shape before any cell was trusted**: `QuicListener.IsSupported=True`, `QuicConnection.IsSupported=True`, `MsQuicApi.Version=2.6.4.0`, `MsQuicApi.MsQuicLibraryVersion=libmsquic.dylib 2.6.4.0 (Unknown)`, `MsQuicApi.NotSupportedReason=<null>`, `MsQuicApi.UsesSChannelBackend=False`, and the same binary without the variable printed `IsSupported=False` with `NotSupportedReason=Unable to load MsQuic library version '2'`. The platform arm was then run in that shape as a control and completed a 3 s cell at 394.0 µs per transfer against 57.7 datagrams sent and 57.7 received, so the platform arm is genuinely reachable here and the managed arm is not standing in for a missing peer. One further control, because it is the way this cell goes wrong: `gcm-micro` printed `fresh-protector-cipher=System.Security.Cryptography.AesGcm policy-enabled=False` with the switch unset, so the shipped macOS default really is the platform cipher and the `=1` arm is a real switch and not a no-op.

### The managed AES-GCM switch, A/B on one build

`TITANIUM_MANAGED_AESGCM=1` forces `QuicManagedAesGcm`, `=0` forces the platform `System.Security.Cryptography.AesGcm`. `QuicManagedAesGcm.ManagedByDefault` is still Linux-only, so the `=0` arm is what macOS ships today and the `=1` arm is what it would ship if the default changed. Wall time is the probe's `us-per-transfer`; datagrams are the system-wide IPv4 UDP counters in the same window; ACK-only datagrams and the AEAD time are the managed path's own counters; allocation is the all-thread bytes per transfer.

| Window | Arm | Wall µs/transfer | Op median | CPU µs/transfer | Datagrams sent | ACK-only | AEAD µs/transfer | Allocated bytes |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | managed | 658.5 | 618.2 | 4303.2 | 73.7 | 24.8 | 72.79 | 78,813 |
| 1 | platform | 825.3 | 791.3 | 4724.2 | 72.4 | 24.2 | 687.63 | 76,852 |
| 2 | platform | 846.3 | 810.5 | 4774.2 | 72.4 | 24.2 | 703.14 | 76,840 |
| 2 | managed | 672.8 | 628.2 | 4415.7 | 73.7 | 24.8 | 74.41 | 78,879 |
| 3 | managed | 681.7 | 643.9 | 4492.6 | 73.7 | 24.8 | 74.98 | 78,820 |
| 3 | platform | 828.8 | 800.2 | 4676.8 | 72.4 | 24.2 | 694.54 | 76,829 |
| **Median** | **managed** | **672.8** | **628.2** | **4415.7** | **73.7** | **24.8** | **74.41** | **78,820** |
| **Median** | **platform** | **828.8** | **800.2** | **4724.2** | **72.4** | **24.2** | **694.54** | **76,840** |

**What the managed cipher is worth per transfer on macOS: 156.0 µs, 18.8% of the 828.8 µs platform-cipher transfer.** The managed arm runs at 0.812 of the platform-cipher arm's wall time — 1.23× the throughput. Both arms are tight (managed 658.5 to 681.7 µs, a 23.2 µs span; platform 825.3 to 846.3 µs, a 21.0 µs span), and the two arms do not overlap in any window, so the gap is far outside the spread. CPU per transfer falls 4724.2 → 4415.7 µs (6.5%), which is less than the wall fall because the transfer is not CPU-bound: CPU is 5.6 to 6.6× the wall on both arms, so the wall saving is what the critical path gets, not what the whole process saves.

**The gain is entirely in the cipher, and it is larger in the packet path than in isolation.** The AEAD time summed over both endpoints and all threads falls from 694.54 to 74.41 µs per transfer, **9.3×**, at an unchanged call count: 72.45 seals and 72.45 opens per transfer on the platform arm against 73.7 and 73.7 on the managed arm. Divided out, the platform cipher costs **4.79 µs per in-packet AEAD call** (694.54 / 144.9) where this session's `probe gcm-micro` priced an isolated 1,440-byte decrypt at **3.091 µs** and an encrypt at 2.839 µs; the managed cipher costs **0.51 µs** in-packet against **0.430 µs** isolated. So the 7× micro-benchmark advantage becomes 9.3× in the packet path, because the platform call degrades under the concurrency the path has and the managed one barely does. That is the answer to the question this unit was asked: the isolated 0.430-against-3.091 µs does show up in the packet path, and it shows up slightly larger, not smaller. (Both micro-benchmark columns here are this session's; the 3.133 µs in the unit's brief was an earlier session, and the platform side reads 3.091 µs today, so the ratio being compared is 7.2× isolated against 9.3× in-packet.)

**The wire does not move, and that matters because everything else here is a datapath number.** Datagrams sent are 73.7 managed against 72.4 platform (+1.8%), ACK-only datagrams 24.8 against 24.2 (+2.5%), and the loopback capture inside the same windows puts the mean packet at 967 against 969 bytes. A `tcpdump` of `lo0` over the managed `=1` arm puts **42.8 of the datagrams at 1,476 bytes of UDP payload per transfer** (230,692 of them over 5,392 transfers), which is the `ProbeCeiling` the `8e3c90794` search settled on, so the managed data datagrams are at the path ceiling exactly as on the platform arm. The 1.3-datagram gap is an acknowledgement-timing artefact of the managed arm finishing each transfer 156 µs sooner, not a size or MTU difference. Nothing here reopens the wire.

**Allocation goes the wrong way and is recorded, not gated.** The managed cipher allocates 78,820 bytes per transfer against 76,840, about 2.0 KB more. About 64 KB of each figure is the harness's own 65,536-byte read buffer, so the stack's own share is roughly 14.8 KB against 12.8 KB. This is not a reason to keep the platform cipher — the time win is 18.8% and the allocation difference is 2.6% of a column that is mostly the harness — but it is a real term and it is not explained by this unit.

### Header protection on Arm64

`QuicAesBlock.IsSupported` is `Aes.IsSupported && Sse2.IsSupported`, which is x86-only by construction, so on Arm64 `QuicHeaderProtection` never gets the instruction block and falls to `_aes.EncryptEcb(sample, encrypted, PaddingMode.None)` on the cached `Aes` object — one CommonCrypto call per packet, on the seal and again on the open. The fallback is visible in the run: with the counters on, `platform-mask-objects=12` in every window, and 12 is the number of header-protection objects the probe built, so not one of them took the instruction path. `ArmAes.IsSupported=True` and `ArmAdvSimd.IsSupported=True` on this machine, so the instructions a fix would use are present; only the guard excludes them.

**Count.** The mask count is **144.9 per transfer** on the platform-cipher arm and 147.4 on the managed-cipher arm, and it is exactly the AEAD call count: 72.45 seals plus 72.45 opens = 144.9, one mask per seal and one per open, which is what the code says (`Seal` calls `_header.Protect` once, `OpenFrom` calls `_header.Remove` once). So the count is not an estimate and does not depend on the instrument: **one mask per datagram authenticated, 145 per 64 KiB transfer.**

**Cost, timed in place.** The instrumentation is probe-only and lives in a `git archive` copy of HEAD in `/tmp` that was deleted afterwards; the repository was never modified. It brackets the `Mask` call with `Stopwatch.GetTimestamp()` and accumulates into a per-thread padded slot, so the hot path adds no shared-cache-line contention — a first version used one `Interlocked` pair and reported 778 ns per mask on the managed arm and 610 on the platform arm, which was the contention and the arm's throughput difference, not the cipher. The clock pair itself was priced at **20.9 ns** in the same process and is subtracted below.

| Window | Arm | Masks/transfer | HP µs/transfer | ns/mask | ns/mask net of the clock | Wall µs/transfer |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 1 | managed | 147.29 | 115.058 | 781.2 | 760.3 | 686.5 |
| 1 | platform | 144.86 | 88.182 | 608.7 | 587.8 | 817.7 |
| 2 | platform | 144.90 | 87.840 | 606.2 | 585.3 | 823.5 |
| 2 | managed | 147.58 | 110.072 | 745.8 | 724.9 | 653.9 |
| 3 | managed | 147.64 | 111.123 | 752.7 | 731.7 | 670.8 |
| 3 | platform | 144.81 | 86.641 | 598.3 | 577.4 | 813.8 |
| **Median** | **platform** | **144.86** | **87.840** | **606.2** | **585.3** | **817.7** |

**Header-protection cost per transfer on macOS: 87.8 µs measured, 84.8 µs net of the clock reads, over 144.9 masks** — **10.2% of the 828.8 µs platform-cipher transfer** on the uninstrumented build and 10.4% of the 817.7 µs instrumented one. That is the price of one `Aes.EncryptEcb` per packet today. (The managed-cipher arm reads 731.7 ns per mask and 107.9 µs per transfer, higher only because that arm completes more transfers per second and therefore makes the same calls more concurrently.)

**What one mask costs on its own, and why the in-place figure is higher.** The same machine, a plain Release console probe, 200,000 calls per pass, medians of seven passes:

| Shape | ns per 16-byte block | Note |
| --- | ---: | --- |
| `Aes.EncryptEcb`, single thread | **242 to 253** | what the packet path calls today; a fresh `Aes` per call is 565 |
| cached `ICryptoTransform.TransformBlock` on the same `Aes` | **19.2** | a cheaper platform shape the code does not use |
| AES-128 block from the Arm AES instructions (what `QuicAesBlock` would be on Arm64) | **3.8** | key schedule once, then ten `AESE`, nine `AESMC` and one `EOR` |
| `Aes.EncryptEcb`, 8 threads calling at once | **3,141** | per-thread `Aes`, own key schedule, 100,000 calls each |

The isolated 242 to 253 ns against the in-place 585 ns is a **2.3× gap, and it is real rather than a measurement defect**: the platform ECB call does not scale with threads. The same probe walking the thread count read **253 ns with one thread, 314 with two, 399 with four and 3,141 with eight**, so the call serialises somewhere inside CommonCrypto once several pool threads are sealing and opening at the same time. The packet path runs several pool threads at once — total process CPU is 5.6 to 6.6× the wall time on both arms, so on average about six threads are executing at any moment — which is exactly the regime where the call costs more than three times what the micro-benchmark says, and the managed-cipher arm pays more per mask (731.7 ns against 585.3) purely because it completes more transfers per second and therefore makes the calls more concurrently. The in-place figure is the honest one for pricing a fix, and the isolated one is the floor.

**What the Arm64 header-protection path would be worth: about 84.8 µs per transfer, 10.2% of the platform-cipher transfer, taking the managed bulk cell from 828.8 to roughly 744 µs and its ratio against the platform arm from 0.475 to about 0.529.** The arithmetic is 144.9 masks × 585.3 ns of in-place cost removed and 144.9 × 3.8 ns = 0.55 µs of instruction cost added, and removing the platform call removes the serialisation with it, so the 84.8 µs is recoverable and not merely displaced. That is **much bigger than anything left in Phase G on macOS** — the plan's own ceilings there are about 1.7 µs for thread-pool items and about 1.2 µs for receive calls, and G1a already closed the AEAD call count at about 1 µs. And it does not touch the wire, the datagram count, the MTU, the ACK frequency, the listener shape or any native call boundary — the mask is one 16-byte block encryption on data the code already has in a stack buffer, which is the same constant-time instruction sequence a `QuicAesBlock` on Arm64 would run. Stacked on the managed cipher the two are not additive by arithmetic, because the 84.8 µs was measured against a transfer that still paid the platform AEAD; against the managed-cipher arm (672.8 µs, 147.4 masks at 731.7 ns = 107.9 µs of mask time) the same fix would take it to roughly 565 µs, which is a cell ratio near 0.70. That second figure is an estimate and is labelled one.

**Verdict on the two, plainly.** The managed cipher on macOS is **worth having and is not small**: 156 µs and 18.8% per 64 KiB transfer, 9.3× on the summed AEAD time, at an unchanged wire and a 2 KB allocation cost. The Arm64 header protection is **also not small — 84.8 µs and 10.2%** — and it is the cheaper of the two to build: no key handling, no tag, no GHASH, one block per packet, the same instruction shape the x86 class already has with `AESE`/`AESMC` in place of `AESENC`/`AESENCLAST`. **Step 2 is worth doing on this evidence.** Neither number, alone or together, closes the bulk cell: 0.529 with header protection, about 0.70 with both, against a 0.98 bar. What they do is take the cell from 0.475 to about 0.70 without touching the datapath, which changes what the remaining gap is made of.

Limits. Three windows per arm of 8 s, so a difference under about 5 µs on the cell or 0.1 datagrams is not claimed; the switch arms are separated by 156 µs, far outside that. The header-protection timing is from a probe-only instrumented copy and its clock pair costs 20.9 ns of the 606.2 ns it measures, which is subtracted and stated rather than hidden. The mask count is the AEAD call count by construction and is therefore exact. The 8-thread 3,141 ns figure is oversubscription on an M1's 4 performance and 4 efficiency cores as well as whatever internal serialisation the platform call has; the 1/2/4-thread points show the serialisation, and the 8-thread point is quoted as the regime the packet path reaches rather than as a clean single-cause number. Absolute microseconds are this session's on an idle machine; the platform arm's own control run read 394.0 µs here against 483.2 µs recorded at `2abb109e2`, so the platform side is the loose one and the managed-cipher ratio would be better, not worse, against the older reading. Nothing was installed, `~/.zshrc` and `DOTNET_ROOT` were not changed, `DYLD_LIBRARY_PATH` was per launch only, and the `/tmp` scratch trees were deleted.

## E2: managed CPU profile and intrinsic support

Measurement only. No product code changed, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` changed, no test changed, and no pull request or merge. The wire was not reopened: no datagram count, size, MTU, ACK frequency or listener-shape question is asked or answered here. Part A is the Linux CPU profile that drives Step 4 of the QUIC datapath redesign; Part B is what .NET 10 actually exposes for vector-width AES and CLMUL, printed rather than inferred from a CPU model name.

**Method, Part A.** linuxmini (hostname `LinuxMini`, Ubuntu 26.04.1 LTS, kernel `7.0.0-44-generic`, 12 logical processors, AMD Ryzen 5 7640HS, .NET 10.0.15 on SDK 10.0.404). Release build of `Titanium.Managed.Benchmarks` in a detached worktree at `~/work/e2-profile` pinned to `3f35f9d6b`, never in the shared `~/work/twp`. `perf record -F 997 -e cycles -g -k 1` attached to `probe quic-cell managed 8 20 1000 0`: the fixed bulk cell, 16 back-to-back 64 KiB transfers on one warm connection, 20 warm-up operations, an 8 s measured window. **`-k 1` is required**, not optional: without it `perf inject --jit` refuses with `jitted code must be sampled with perf record -k 1` and every managed frame stays a raw address, which is exactly what F3 recorded. `DOTNET_PerfMapEnabled=1` and `DOTNET_EnableWriteXorExecute=0` on the profiled process. `TITANIUM_MANAGED_AESGCM`, `TITANIUM_UDP_OFFLOAD` and `TITANIUM_QUIC_PLATFORM_LISTENER` unset, so the arm is the shipped Linux default, managed cipher included. Both peers in one process, loopback ephemeral ports, no soak, no 10k sample. Governor `powersave` before and after on every CPU and never written; `perf_event_paranoid` -1 before and after and never written. Nothing was installed.

**Load, and what it means.** Load average at each window's start was **1.87, 2.14 and 1.55** and after it 2.07, 2.29 and 1.94 (the first session, which used an explicit 6 s pause, read 1.75). **The 2.14 window is above the 2 this unit names**, so absolute microseconds from it are the loosest of the three; the *shares* are not affected by load in the way the times are, and the three windows agree to within a few percent on every share below. Two independent sessions were taken before these three and agree with them (managed-leaf total 125.6 and 134.7 µs, AEAD 37.6 and 40.4 µs), so the split is not a one-window artefact.

**Samples and exclusions.** 42,336 / 39,424 / 36,117 samples captured; **15,864 / 14,150 / 12,967 (37.5% / 35.9% / 35.9%) were removed**, leaving **26,472 / 25,274 / 23,150** after exclusion. The exclusion is the mandated one and nothing else: every sample whose stack contains `sched_yield` or any `LowLevelLifoSemaphore` wait frame. Shares below are of the kept samples. Microseconds are kept-sample count × (the probe's own process CPU per transfer, all threads, user plus kernel, ÷ samples captured), so the excluded spin keeps its share of the total and the kept frames are not inflated. CPU per transfer in these three windows was 854.8, 843.1 and 815.5 µs, with wall 147.4, 145.4 and 142.6 µs, so the process burns 5.7 to 5.8 cores' worth for one connection moving one 64 KiB transfer at a time. Counters are the same in every window: 53.8 to 53.9 seals and the same number of opens per transfer, 66243 to 66278 plaintext bytes per seal, 48.2 listener datagrams, 2.3 to 2.4 listener wakes, 5.6 to 5.7 client datagrams, 5.4 to 5.6 ACK-only datagrams, 13.6 to 13.7 send syscalls, 28.3 to 28.4 thread-pool items, 66.3 KB allocated per transfer.

**One caveat the brief's exclusion list does not cover, measured rather than glossed.** Of the kept samples, **9,876 (39.1% of kept, 211.2 µs/transfer) have a `libcoreclr` leaf whose stack is cut at `start_thread`/`__clone3`**, and 9,750 of those sit under `PortableThreadPool+WorkerThread::WorkerThreadStart`: the thread pool's own worker loop, spinning for work with a stack the frame pointer chain does not resolve inside `libcoreclr`. This is the population F3 described in the same words and it is **not** caught by either mandated exclusion. It costs nothing in the managed population below (a spinning worker has no `Titanium.Quic` or `System.Private.CoreLib` frame in it), but it is 39% of everything the profile keeps and must not be read as protocol time. Removing it leaves a "protocol-only" population of 15,398 samples (329.3 µs/transfer) that contains every figure quoted here.

**Two self views, because a managed frame's leaf is usually not managed.** `SELF` is perf's own leaf attribution: the sample's leaf frame is that exact function. For a frame that P/Invokes, the leaf is the kernel, so `SELF` is small and is the right basis for comparing against F3. A second view, `INNER-SELF`, attributes a sample to the innermost frame of the module and folds any native callee below it in; it is the "what does this managed frame cost including the syscall it makes" view and is used only where the syscall is the point. `INCLUSIVE` is the function appearing anywhere in the stack. F3's "managed Titanium and .NET library code" bucket was leaf-module attribution, so **`SELF` is the basis used for the AEAD/non-AEAD split**, and it is what makes the numbers directly comparable to F3's 129.1 µs.

### The two ranked lists

Window 3 (the middle one: 126.3 µs managed, 38.4 µs AEAD, 88.0 µs non-AEAD) is tabulated. The three windows are 129.7 / 126.3 / 123.2 µs managed, 37.9 / 38.4 / 36.0 µs AEAD and 91.8 / 88.0 / 87.2 µs non-AEAD, and no entry moves by more than a rank or two between them.

**`Titanium.Quic`, self CPU, top 25** (share of kept samples; µs per transfer, all threads):

| # | share | n | µs | function |
| ---: | ---: | ---: | ---: | --- |
| 1 | 5.96% | 1507 | 32.2 | `QuicManagedAesGcm::Bulk` |
| 2 | 1.12% | 284 | 6.1 | `QuicPacketProtector::Decrypt` |
| 3 | 1.07% | 270 | 5.8 | `QuicManagedAesGcm::Crypt` |
| 4 | 0.42% | 107 | 2.3 | `QuicFlow::TakeReady` |
| 5 | 0.41% | 104 | 2.2 | `ManagedQuicListener::AcceptDatagramAsync` |
| 6 | 0.34% | 86 | 1.8 | `QuicHeaderProtection::Apply` |
| 7 | 0.32% | 82 | 1.8 | `QuicConnectionCore::IndexOf` |
| 8 | 0.31% | 79 | 1.7 | `QuicPacketProtector::Seal` |
| 9 | 0.30% | 76 | 1.6 | `QuicPacketProtector::OpenFrom` |
| 10 | 0.29% | 74 | 1.6 | `QuicFrameReader::TryNext` |
| 11 | 0.27% | 69 | 1.5 | `QuicPathCounters::AeadSeal` |
| 12 | 0.27% | 68 | 1.5 | `UdpSocketTransport::EndpointFor` |
| 13 | 0.27% | 68 | 1.5 | `QuicHeaderProtection::Mask` |
| 14 | 0.27% | 67 | 1.4 | `QuicLossRecovery::OnPacketSent` |
| 15 | 0.27% | 67 | 1.4 | `QuicConnectionCore::StageReady` |
| 16 | 0.23% | 59 | 1.3 | `QuicConnectionCore::TryStageSealed` |
| 17 | 0.21% | 52 | 1.1 | `QuicConnectionSession+<RunClientAsync>d__77::MoveNext` |
| 18 | 0.21% | 52 | 1.1 | `QuicLossRecovery::ReleasePayload` |
| 19 | 0.20% | 51 | 1.1 | `QuicConnectionCore::PollTransmit` |
| 20 | 0.20% | 50 | 1.1 | `QuicLossRecovery::CollectAcked` |
| 21 | 0.19% | 47 | 1.0 | `QuicPathCounters::AeadOpen` |
| 22 | 0.15% | 39 | 0.8 | `QuicFrameReader::Take` |
| 23 | 0.15% | 39 | 0.8 | `QuicReceiveRing::Write` |
| 24 | 0.15% | 38 | 0.8 | `ManagedQuicListener+<RunAsync>d__24::MoveNext` |
| 25 | 0.15% | 37 | 0.8 | `UdpSocketTransport+<SendBatchAsync>d__48::MoveNext` |

**`Titanium.Quic`, inclusive CPU, top 25:**

| # | share | n | µs | function |
| ---: | ---: | ---: | ---: | --- |
| 1 | 30.08% | 7603 | 162.6 | `UdpSocketTransport+ReceiveOp::OnSocket` |
| 2 | 22.86% | 5778 | 123.6 | `ManagedQuicStream+ReadOp::IThreadPoolWorkItem.Execute` |
| 3 | 20.83% | 5265 | 112.6 | `ManagedQuicStream+<WriteAsync>d__34::MoveNext` |
| 4 | 20.58% | 5201 | 111.2 | `ManagedQuicListener+<RunAsync>d__24::MoveNext` |
| 5 | 19.38% | 4897 | 104.7 | `QuicConnectionSession::FlushAsync` |
| 6 | 16.02% | 4049 | 86.6 | `QuicConnectionSession+<FlushQueuedAsync>d__61::MoveNext` |
| 7 | 10.42% | 2633 | 56.3 | `UdpSocketTransport+<SendBatchAsync>d__48::MoveNext` |
| 8 | 10.06% | 2542 | 54.4 | `QuicConnectionCore::AcceptDatagram` |
| 9 | 9.09% | 2298 | 49.1 | `ManagedQuicListener::AcceptDatagramAsync` |
| 10 | 8.65% | 2186 | 46.7 | `QuicConnectionSession+<RunClientAsync>d__77::MoveNext` |
| 11 | 8.34% | 2108 | 45.1 | `QuicConnectionCore::StageReady` |
| 12 | 7.00% | 1770 | 37.9 | `QuicConnectionCore::SealAndStage` |
| 13 | 6.55% | 1655 | 35.4 | `ManagedQuicListener+<CompleteAsync>d__32::MoveNext` |
| 14 | 6.45% | 1630 | 34.9 | `ManagedQuicListener+<CompleteBatchSlowAsync>d__28::MoveNext` |
| 15 | 6.28% | 1588 | 34.0 | `ManagedQuicListener::CompleteBatchSlowAsync` |
| 16 | 6.05% | 1530 | 32.7 | `QuicManagedAesGcm::Bulk` |
| 17 | 5.91% | 1494 | 31.9 | `QuicConnectionCore::TryOpen` |
| 18 | 5.85% | 1478 | 31.6 | `QuicPacketProtector::OpenFrom` |
| 19 | 5.28% | 1334 | 28.5 | `UdpSocketTransport+<SendAsync>d__47::MoveNext` |
| 20 | 5.09% | 1286 | 27.5 | `QuicPacketProtector::Seal` |
| 21 | 4.87% | 1232 | 26.3 | `QuicPacketProtector::Decrypt` |
| 22 | 4.31% | 1090 | 23.3 | `QuicManagedAesGcm::Crypt` |
| 23 | 3.67% | 927 | 19.8 | `QuicConnectionCore::TakePayload` |
| 24 | 3.04% | 768 | 16.4 | `UdpSocketTransport+ReceiveOp::Pump` |
| 25 | 2.56% | 647 | 13.8 | `ManagedQuicStream::WriteAsync` |

**`System.Private.CoreLib`, self CPU, top 25:**

| # | share | n | µs | function |
| ---: | ---: | ---: | ---: | --- |
| 1 | 0.95% | 239 | 5.1 | `System.SpanHelpers::Memmove` |
| 2 | 0.53% | 135 | 2.9 | `System.Threading.ThreadPoolWorkQueue::Dispatch` |
| 3 | 0.36% | 92 | 2.0 | `System.Buffers.SharedArrayPool<byte>::Rent` |
| 4 | 0.29% | 73 | 1.6 | `PortableThreadPool+WorkerThread::MaybeAddWorkingWorker` |
| 5 | 0.26% | 66 | 1.4 | `System.Threading.ThreadPool::UnsafeQueueUserWorkItem` |
| 6 | 0.23% | 58 | 1.2 | `System.Threading.ThreadPoolWorkQueue::Dequeue` |
| 7 | 0.23% | 57 | 1.2 | `System.Buffers.SharedArrayPool<byte>::Return` |
| 8 | 0.22% | 56 | 1.2 | `PortableThreadPool+WorkerThread::TakeActiveRequest` |
| 9 | 0.22% | 56 | 1.2 | `ArraySortHelper<QuicLossRecovery+Flight>::IntroSort` |
| 10 | 0.21% | 52 | 1.1 | `System.SpanHelpers::ClearWithReferences` |
| 11 | 0.15% | 37 | 0.8 | `PortableThreadPool+WorkerThread::WorkerThreadStart` |
| 12 | 0.14% | 35 | 0.7 | `Dictionary<ulong,object>+Enumerator::MoveNext` |
| 13 | 0.12% | 30 | 0.6 | `PortableThreadPool+WorkerThread::RemoveWorkingWorker` |
| 14 | 0.11% | 29 | 0.6 | `System.Threading.ThreadPoolWorkQueue::Enqueue` |
| 15 | 0.09% | 24 | 0.5 | `System.SpanHelpers::ClearWithoutReferences` |
| 16 | 0.09% | 23 | 0.5 | `ReadOnlySpan<byte>::get_Item` |
| 17 | 0.07% | 18 | 0.4 | `CastHelpers::IsInstanceOfClass` |
| 18 | 0.05% | 13 | 0.3 | `System.Threading.ExecutionContext::RunInternal` |
| 19 | 0.05% | 12 | 0.3 | `System.Buffer::ZeroMemoryInternal` |
| 20 | 0.05% | 12 | 0.3 | `ArraySortHelper<QuicLossRecovery+Flight>::InsertionSort` |
| 21 | 0.04% | 11 | 0.2 | `System.Array::Clear` |
| 22 | 0.04% | 10 | 0.2 | `List<QuicConnectionCore+Staged>::RemoveAt` |
| 23 | 0.04% | 10 | 0.2 | `System.Array::Copy` |
| 24 | 0.04% | 9 | 0.2 | `Dictionary<ulong,object>::FindValue` |
| 25 | 0.04% | 9 | 0.2 | `PortableThreadPool+WorkerThread::ShouldStopProcessingWorkNow` |

**`System.Private.CoreLib`, inclusive CPU, top 25:**

| # | share | n | µs | function |
| ---: | ---: | ---: | ---: | --- |
| 1 | 95.56% | 24153 | 516.5 | `System.Threading.Thread::StartCallback` |
| 2 | 86.63% | 21895 | 468.2 | `PortableThreadPool+WorkerThread::WorkerThreadStart` |
| 3 | 56.97% | 14398 | 307.9 | `System.Threading.ThreadPoolWorkQueue::Dispatch` |
| 4 | 50.79% | 12836 | 274.5 | `System.Threading.ExecutionContext::RunInternal` |
| 5 | 20.65% | 5219 | 111.6 | `AsyncStateMachineBox<ManagedQuicListener+<RunAsync>d__24>::MoveNext` |
| 6 | 20.29% | 5127 | 109.6 | `System.Threading.Tasks.Task::RunContinuations` |
| 7 | 20.28% | 5126 | 109.6 | `AwaitTaskContinuation::RunOrScheduleAction` |
| 8 | 20.26% | 5120 | 109.5 | `AsyncStateMachineBox<QuicBenchHarness+<Transfer>d__13>::MoveNext` |
| 9 | 19.61% | 4956 | 106.0 | `System.Threading.ThreadPool+<>c::<.cctor>b__48_0` |
| 10 | 19.36% | 4894 | 104.7 | `AsyncTaskMethodBuilder<VoidTaskResult>::SetExistingTaskResult` |
| 11 | 18.64% | 4712 | 100.8 | `AsyncTaskMethodBuilder::SetResult` |
| 12 | 8.71% | 2202 | 47.1 | `AsyncStateMachineBox<QuicConnectionSession+<RunClientAsync>d__77>::MoveNext` |
| 13 | 3.58% | 905 | 19.4 | `AsyncMethodBuilderCore::Start` |
| 14 | 3.36% | 849 | 18.2 | `ManualResetValueTaskSourceCore<UdpReceived>::SignalCompletion` |
| 15 | 3.36% | 848 | 18.1 | `ManualResetValueTaskSourceCore<UdpReceived>::SetResult` |
| 16 | 3.30% | 835 | 17.9 | `AsyncTaskMethodBuilder::Start` |
| 17 | 2.63% | 665 | 14.2 | `AsyncStateMachineBox<QuicBenchHarness+<TransferRepeated>d__14>::ExecutionContextCallback` |
| 18 | 2.63% | 665 | 14.2 | `AsyncStateMachineBox<QuicBenchHarness+<Transfer>d__13>::ExecutionContextCallback` |
| 19 | 2.53% | 640 | 13.7 | `AsyncStateMachineBox<QuicBenchHarness+<TransferRepeated>d__14>::MoveNext` |
| 20 | 2.49% | 630 | 13.5 | `AsyncStateMachineBox<ManagedQuicListener+<RunAsync>d__24>::ExecutionContextCallback` |
| 21 | 2.47% | 624 | 13.3 | `AsyncValueTaskMethodBuilder::Start` |
| 22 | 2.29% | 580 | 12.4 | `AsyncStateMachineBox<QuicBenchHarness+<ReadExactly>d__21>::ExecutionContextCallback` |
| 23 | 1.83% | 463 | 9.9 | `AsyncStateMachineBox<QuicBenchHarness+<ReadExactly>d__21>::MoveNext` |
| 24 | 1.30% | 328 | 7.0 | `AsyncStateMachineBox<QuicConnectionSession+<RunClientAsync>d__77>::ExecutionContextCallback` |
| 25 | 1.19% | 301 | 6.4 | `System.SpanHelpers::Memmove` |

The CoreLib inclusive list is almost entirely the async/thread-pool machinery, and its top entries are thread roots rather than costs: `StartCallback` at 95.6% is every pool thread's entry, and the `AsyncStateMachineBox<...>::MoveNext` entries are the continuations themselves. These are the price of the shape (async receive, pool dispatch), not protocol work; the protocol work is the 126.3 µs in the two `Titanium.Quic` tables and in the CoreLib self column.

### The AEAD / non-AEAD split

The population is F3's basis: samples whose **leaf** is a jitted `Titanium.Quic`, `Titanium.Quic.UdpOffload` or `System.Private.CoreLib` frame. That is F3's "managed Titanium and .NET library code" bucket, 129.1 µs there.

| | Window 1 | Window 2 | Window 3 |
| --- | ---: | ---: | ---: |
| managed library leaf total, µs/transfer | 129.7 | 126.3 | 123.2 |
| of which **AEAD** (`QuicManagedAesGcm` in the stack) | **37.9** | **38.4** | **36.0** |
| of which **non-AEAD managed protocol** | **91.8** | **88.0** | **87.2** |
| AEAD : non-AEAD | 1 : 2.42 | 1 : 2.29 | 1 : 2.42 |
| AEAD share of the managed population | 29.2% | 30.4% | 29.2% |

**The 40/80 split holds, and the non-AEAD half is slightly the larger of the two.** F3 established about 40 µs of AEAD and about 80 µs of other managed protocol CPU per transfer. Sampling reads **37.9 / 38.4 / 36.0 µs of AEAD** and **91.8 / 88.0 / 87.2 µs of non-AEAD**, so the ratio is 1 : 2.3 to 1 : 2.4 rather than F3's implied 1 : 2.0. The AEAD figure is the cycles actually inside the cipher body; the probe's own in-path timer, which is a `Stopwatch` pair around the whole call, reads 47.1 / 47.4 / 46.9 µs in the same windows, and F3's 40 µs and G1a's 52.8 µs sit either side of that band, so nothing here contradicts either of them. Of the AEAD half, 84% is `QuicManagedAesGcm::Bulk` (the four-block loop), 15% is `Crypt` (the GHASH setup, the AAD block and the tag), and the remainder is `Decrypt`'s `FixedTimeEquals` and `Check`. **The point of this profile is the other 88 µs, and it is not one frame.**

**The non-AEAD managed protocol CPU, frame by frame** (window 3, denominator 4,113 non-AEAD samples = 88.0 µs; share is of the non-AEAD half):

| # | share | n | µs | frame |
| ---: | ---: | ---: | ---: | --- |
| 1 | 6.90% | 284 | 6.1 | `QuicPacketProtector::Decrypt` |
| 2 | 5.74% | 236 | 5.0 | `System.SpanHelpers::Memmove` (CoreLib) |
| 3 | 3.28% | 135 | 2.9 | `ThreadPoolWorkQueue::Dispatch` (CoreLib) |
| 4 | 2.60% | 107 | 2.3 | `QuicFlow::TakeReady` |
| 5 | 2.53% | 104 | 2.2 | `ManagedQuicListener::AcceptDatagramAsync` |
| 6 | 2.24% | 92 | 2.0 | `SharedArrayPool<byte>::Rent` (CoreLib) |
| 7 | 2.09% | 86 | 1.8 | `QuicHeaderProtection::Apply` |
| 8 | 1.99% | 82 | 1.8 | `QuicConnectionCore::IndexOf` |
| 9 | 1.92% | 79 | 1.7 | `QuicPacketProtector::Seal` |
| 10 | 1.85% | 76 | 1.6 | `QuicPacketProtector::OpenFrom` |
| 11 | 1.80% | 74 | 1.6 | `QuicFrameReader::TryNext` |
| 12 | 1.77% | 73 | 1.6 | `WorkerThread::MaybeAddWorkingWorker` (CoreLib) |
| 13 | 1.68% | 69 | 1.5 | `QuicPathCounters::AeadSeal` **(probe-only)** |
| 14 | 1.65% | 68 | 1.5 | `UdpSocketTransport::EndpointFor` |
| 15 | 1.65% | 68 | 1.5 | `QuicHeaderProtection::Mask` |
| 16 | 1.63% | 67 | 1.4 | `QuicLossRecovery::OnPacketSent` |
| 17 | 1.63% | 67 | 1.4 | `QuicConnectionCore::StageReady` |
| 18 | 1.60% | 66 | 1.4 | `ThreadPool::UnsafeQueueUserWorkItem` (CoreLib) |
| 19 | 1.43% | 59 | 1.3 | `QuicConnectionCore::TryStageSealed` |
| 20 | 1.41% | 58 | 1.2 | `ThreadPoolWorkQueue::Dequeue` (CoreLib) |
| 21 | 1.39% | 57 | 1.2 | `SharedArrayPool<byte>::Return` (CoreLib) |
| 22 | 1.36% | 56 | 1.2 | `WorkerThread::TakeActiveRequest` (CoreLib) |
| 23 | 1.36% | 56 | 1.2 | `ArraySortHelper<QuicLossRecovery+Flight>::IntroSort` (CoreLib) |
| 24 | 1.26% | 52 | 1.1 | `QuicConnectionSession+<RunClientAsync>d__77::MoveNext` |
| 25 | 1.26% | 52 | 1.1 | `QuicLossRecovery::ReleasePayload` |
| 26 | 1.26% | 52 | 1.1 | `System.SpanHelpers::ClearWithReferences` (CoreLib) |
| 27 | 1.24% | 51 | 1.1 | `QuicConnectionCore::PollTransmit` |
| 28 | 1.22% | 50 | 1.1 | `QuicLossRecovery::CollectAcked` |
| 29 | 1.14% | 47 | 1.0 | `QuicPathCounters::AeadOpen` **(probe-only)** |
| 30 | 0.95% | 39 | 0.8 | `QuicFrameReader::Take` |

The top ten frames are 31.1% of the non-AEAD half, 27.4 µs. No single frame is large enough to be a candidate on its own, which is the answer to the question this profile was asked: the ~88 µs is a floor of many small per-packet steps, not one missing optimisation.

**Grouped into the work areas a change would actually touch** (disjoint, every non-AEAD sample attributed once to its innermost managed frame, summing exactly to 88.0 µs):

| area | share | µs | largest frames in it |
| --- | ---: | ---: | --- |
| packet protection: header protect/unprotect, seal/open, nonce | 15.24% | 13.4 | `Decrypt` 6.1, `HP.Apply` 1.8, `Seal` 1.7, `OpenFrom` 1.6, `HP.Mask` 1.5 |
| stream, flow control and session dispatch | 13.96% | 12.3 | `TakeReady` 2.3, `AcceptDatagramAsync` 2.2, `RunClientAsync` 1.1 |
| buffer copying and pooling | 13.01% | 11.4 | `Memmove` 5.0, `ArrayPool.Rent` 2.0, `ArrayPool.Return` 1.2, `ClearWithReferences` 1.1 |
| connection core: route, open, seal-and-stage, stage, take, transmit | 12.81% | 11.3 | `IndexOf` 1.8, `StageReady` 1.4, `TryStageSealed` 1.3, `PollTransmit` 1.1 |
| thread-pool dispatch and scheduling | 12.79% | 11.2 | `WorkQueue.Dispatch` 2.9, `MaybeAddWorkingWorker` 1.6, `UnsafeQueueUserWorkItem` 1.4 |
| loss recovery and acknowledgement bookkeeping | 8.87% | 7.8 | `OnPacketSent` 1.4, `Flight` `IntroSort` 1.2, `ReleasePayload` 1.1, `CollectAcked` 1.1 |
| transport plumbing inside `Titanium.Quic` | 6.93% | 6.1 | `EndpointFor` 1.5, `ReceiveRing.Write` 0.8 |
| frame parsing and writing | 6.13% | 5.4 | `FrameReader.TryNext` 1.6, `FrameReader.Take` 0.8 |
| UDP syscall shim | 2.12% | 1.9 | `LinuxUdp.Send` 0.7, `ReceiveBatch.FillCoalesced` 0.4 |
| async/await machinery | 0.85% | 0.7 | builders and value-task sources |
| Interop and environment | 0.36% | 0.3 | `GetEnvironmentVariableCore`, P/Invoke stub |
| collections and hashing | 0.07% | 0.1 | comparers, `List` |
| unclassified (48 distinct frames) | 6.86% | 6.0 | of which `PathCounters.AeadSeal`/`AeadOpen` 2.5 is **probe-only** |

**Subtract the instrumentation before pricing anything.** `QuicPathCounters::AeadSeal` and `::AeadOpen` are 2.5 µs (2.8%) of the non-AEAD figure and exist only because the probe turns `QuicPathCounters.Enabled` on, which puts two `Stopwatch.GetTimestamp` pairs on every seal and every open. A shipping build does not pay that, so the honest non-AEAD figure for a product decision is **about 85.5 µs**, and any change that removes AEAD-adjacent work also removes part of that 2.5 µs in the probe but not in the product.

**A second view, for the send path only.** Attributing each sample to the innermost managed frame with its native callee folded in puts 44.0 µs of the non-AEAD population under `UdpOffload.LinuxUdp::SendSegment` (17.15% of it) and 28.5 µs under `UdpSocketTransport+<SendAsync>d__47::MoveNext`, both of them user time of 1.6 to 3.6 µs against 25.7 to 42.4 µs of kernel time. That is the `sendmsg`/`sendmmsg` syscall, already named in F3 as 46.3 µs of `sendmmsg` and 23.1 of `sendmsg`, and it is the kernel's price for the wire the datapath chose; it is not managed protocol CPU and it is not in the 88 µs figure above.

### What Step 4 should target, in order

The whole non-AEAD managed protocol figure is 88.0 µs per transfer (about 85.5 µs net of probe instrumentation), spread over roughly 40 frames with a largest single frame of 6.1 µs. Ranked by addressable size, by whether the work is real, and by whether it can be changed without touching the wire or the listener shape:

1. **`QuicPacketProtector::Decrypt` and the header-protection pair, 13.4 µs (15.2%).** `Decrypt`'s own body is 6.1 µs over about 54 opens, roughly 113 ns per open, and it is the tag comparison, the plaintext clear on a bad tag and the header slice bookkeeping, not the cipher: the cipher is `NoInlining`, so `QuicManagedAesGcm` never appears below it and none of this 6.1 µs is AEAD. With `HP.Apply` 1.8, `Seal` 1.7, `OpenFrom` 1.6 and `HP.Mask` 1.5 this is the one area that is both the largest and the most self-contained: five frames, all per packet, all in one file, none of them touching the datagram count or the wire. **Target this first.**
2. **The send-path copy, inside 11.4 µs of buffer copying and pooling (13.0%).** `SpanHelpers::Memmove` alone is 5.0 µs (5.7%), with `SharedArrayPool<byte>::Rent` 2.0 and `::Return` 1.2. The plan's own candidate 4 — send from `Drain`'s buffer without the second copy into `SendScratch` — is exactly this frame and is measurable here. Second, because the copy is a real memmove of the payload and removing it removes bytes moved, not bookkeeping.
3. **Connection core staging, 11.3 µs (12.8%).** `IndexOf` 1.8 (`QuicConnectionCore.IndexOf`, a linear scan), `StageReady` 1.4, `TryStageSealed` 1.3, `PollTransmit` 1.1, `SealAndStage` 0.7. Several small per-packet list and index operations that a change can consolidate without altering a single byte on the wire.
4. **Loss recovery and acknowledgement bookkeeping, 7.8 µs (8.9%).** Four frames: `OnPacketSent` 1.4, `ReleasePayload` 1.1, `CollectAcked` 1.1, and — worth naming on its own — **`ArraySortHelper<QuicLossRecovery+Flight>::IntroSort` at 1.2 µs plus `InsertionSort` 0.5**, a comparison sort of the flight list that runs per acknowledgement. Sorting per ACK is avoidable work and it is the only frame in the list that looks like an algorithmic choice rather than a per-packet constant.
5. **Flow control and dispatch, 12.3 µs (14.0%), after the four above.** `TakeReady` 2.3 and `AcceptDatagramAsync` 2.2 are the largest single frames left, but this area is entangled with the async shape: `RunClientAsync` and `AcceptDatagramAsync` are continuation entry points, so a change here drifts toward G2 and toward the listener shape. Do it last, and only if the first four do not pay.

**What must not be acted on, recorded and stopped.** The `thread-pool dispatch and scheduling` row is 11.2 µs (12.8%) and it is the price of the async shape; G2 prices the addressable part of it at about 1.7 µs and forbids the rest. The profile contains no evidence that a thread-per-connection or a no-await listener would help — the `libcoreclr` worker-loop spin is 208.5 µs of the raw capture and the async machinery is the largest single CoreLib family, and both would shrink or vanish under a different shape, but **those are forbidden here**: this profile records that the shape is the dominant structural term and stops. No shape change is proposed, prototyped or measured.

### Part B: intrinsic support, printed

Two Release console probes on .NET 10, one per machine, built with the same runtime the cells use (10.0.15 on SDK 10.0.404 on both). The properties are printed at run time; the `V256`/`V512` members are established by **compiling a program that references them and reporting whether it compiles and what it returns**, not by inference from a model name. `Aes`, `Pclmulqdq` and `Avx10v1` were each probed as `X.IsSupported` and as a real call (`Encrypt`, `CarrylessMultiply`) so a member that exists but returns false is distinguishable from one that does not exist.

| | linuxmini | this Windows PC |
| --- | --- | --- |
| CPU | AMD Ryzen 5 7640HS, Family 25 Model 116 | AMD Ryzen 5 7640HS, Family 25 Model 116 |
| CPU feature flags | `aes vaes vpclmulqdq pclmulqdq avx2 avx512f avx512vl gfni`, all present | not read from `/proc`; same part, and the same `IsSupported` results below |
| `Aes.IsSupported` | **True** | **True** |
| `Pclmulqdq.IsSupported` | **True** | **True** |
| `Avx2.IsSupported` | **True** | **True** |
| `Avx512F.IsSupported` | **True** | **True** |
| `Aes.V256` | **does not compile** — `error CS0117: 'Aes' does not contain a definition for 'V256'` | **does not compile** — same `CS0117` |
| `Aes.V512` | **does not compile** — `error CS0117: 'Aes' does not contain a definition for 'V512'` | **does not compile** — same `CS0117` |
| `Avx10v1.V256` | **does not compile** — `error CS0117: 'Avx10v1' does not contain a definition for 'V256'` | **does not compile** — same `CS0117` |
| `Avx10v1.V512` | the type **exists** but has **no `Encrypt`** (`CS0117: 'Avx10v1.V512' does not contain a definition for 'Encrypt'`); its 36 members are integer/FP only (`And`, `Or`, `Xor`, `MultiplyLow`, `PermuteVar64x8`, `Compress`, `Expand`, `DetectConflicts`, …) | same |
| `Pclmulqdq.V256` | **compiles, `IsSupported=True`**, and `CarrylessMultiply` ran and returned 0 for zero inputs | **compiles, `IsSupported=True`**, ran, returned 0 |
| `Pclmulqdq.V512` | **compiles, `IsSupported=True`**, and `CarrylessMultiply` ran | **compiles, `IsSupported=True`**, ran |
| `Avx512Vaes` / `Avx512Vpclmulqdq` types | **absent** from `System.Runtime.Intrinsics.X86` | absent (same assembly) |
| `X86Base.IsSupported` | True | not separately probed; `Avx512F` True implies the same family |

**The statement, plainly, per machine.** **Vector256 and Vector512 AES are not available on .NET 10 on either machine.** `Aes` exposes exactly `Encrypt`, `Decrypt`, `EncryptLast`, `DecryptLast`, `InverseMixColumns`, `KeygenAssist` and `IsSupported`, all on `Vector128`, printed by reflection over the runtime's own `System.Private.CoreLib`; there is no `V256` or `V512` nested type and no `Avx512Vaes` type, and a scan of every public member in the whole `System.Runtime.Intrinsics.X86` namespace whose name contains `ncrypt` returns only those two `Vector128` `Aes` methods. **Vector256 and Vector512 CLMUL are available on .NET 10 on both machines**, and they run: `Pclmulqdq.V256.CarrylessMultiply` and `.V512.CarrylessMultiply` compile, report `IsSupported=True`, and execute. The hardware is not the limit — both machines report `vaes` and `vpclmulqdq` in the CPU flags, and they are the same part — so this is a gap in what .NET 10 exposes, not in what the CPU can do. (`Gfni.V256` and `Gfni.V512` with `GaloisFieldMultiply` and `GaloisFieldAffineTransform` also exist and are supported, which is a second route to a vector-width GHASH.)

**Consequence for Step 3, item 4.** The 8-block `Vector256`/`Vector512` AES rewrite **is not available** on .NET 10 on either machine: there is no VAES intrinsic to write it against, so the AES half of that item cannot be built and must not be planned. The GHASH half is a different story and *is* available: `Pclmulqdq.V256`/`V512` (and `Gfni.V256`/`V512`) exist and run, so a two- or four-lane GHASH is buildable while the AES stays four interleaved `Vector128` blocks as `EncryptBlocks` already does. That is a narrower item than the one the plan describes, and it targets the 15% of the AEAD half that is `Crypt`'s field arithmetic, not the 84% that is `Bulk`'s counter-mode loop. **Nothing was built. Recorded so Step 3 is not planned against an intrinsic that does not exist.**

Limits. Three windows, one arm, no alternation (there is only one arm), so run-to-run drift is not cancelled by pairing; the three windows agree to within 4% on the managed total and 3% on the split, and two earlier sessions agree with them. Absolute microseconds are this session's on a box loaded at 1.55 to 2.14, so they are not compared with F3's 129.1 µs as a regression, only as a split; the shares are what is claimed. The `libcoreclr` worker-loop spin (39.1% of kept samples) is inside every share in this section and is removed only in the "protocol-only" figure quoted in the method. The AEAD figure is cycles inside the cipher; the probe's own in-path timer reads 8 to 10 µs higher because it also counts call entry and exit. `QuicPathCounters` instrumentation is 2.5 µs of the non-AEAD figure and is named rather than subtracted from the tables. The managed-cipher policy is on by default on Linux, so this profile is the shipped Linux path; Windows and macOS were not profiled here. No product code, benchmark cell, test, plan file or pull request was touched, and nothing was installed on either machine.

### Phase F5b: a non-blocking drain of datagrams already queued, on Windows, macOS, and the client

**Label: datapath, fingerprint-neutral. Kept.** The acknowledgement rule is the one Linux already uses inside a batch. The threshold stays two. Out-of-order, Initial, and Handshake packets are still acknowledged at once. No transport parameter, connection id, Initial size, or acknowledgement-frequency change.

**What was wrong.** Off Linux, `UdpSocketTransport.ReceiveQueued` returned 0, so `ManagedQuicListener` ran `CompleteBatchAsync` once per datagram. A 64 KiB transfer then sent about 24 acknowledgement-only datagrams against the platform's 6 to 9.7. `QuicConnectionSession.RunClientAsync` never called `ReceiveQueued` on any operating system, so a burst on the client woke once per datagram too.

**What it does.** On Windows and macOS the same call now drains datagrams the socket already holds, with a non-blocking `ReceiveFrom`, into a pooled batch of the shape `LinuxUdp.ReceiveBatch` already uses (32 slots, 65536 bytes each). The caller sees the same contract: a count, `QueuedDatagram`, `QueuedRemote`, `ReleaseQueued`. A socket that is still blocking is switched for the drain and put back; the Windows send offload already leaves it non-blocking, and that path is left non-blocking. `ReceiveFrom` rejects `MSG_DONTWAIT` (`OperationNotSupported` on both Windows and macOS), so the flag is not used. An empty queue is `Socket.Available == 0` on Windows, which was measured to be exact, and `Socket.Poll(0, SelectRead)` on macOS, because `Available` there reads 0 about eight times in a hundred while a datagram is still queued. `WouldBlock` is the backstop, so the short cells do not pay an exception on an empty drain. Linux keeps `recvmmsg`. With the offload off, and on any other operating system, the call returns 0, which is the path the caller already had.

The listener was not changed. It already holds acknowledgement across `ReceiveQueued` and releases it once in `CompleteBatchAsync`. The release stages one acknowledgement when at least two are waiting, and leaves fewer under the existing delay. That is the seam, and it is unchanged. The client loop now does the same around the datagram that woke it and whatever is already queued behind it: one release, one `NotifyStreams`, one flush. `DatagramPending` gates the extra read, so an empty wake does not issue one, and a datagram that delivered no stream bytes does not wake a reader of its own. `Dispose` does not drop a batch the reader is still walking; `ReleaseQueued` returns it. Dropping it on dispose was a null read during handshake teardown and is fixed.

`WSARecvMsg` with `UDP_COALESCED_INFO` was not built. After the drain, Windows still does about one `ReceiveFrom` per datagram (41 reads and 12 empty stops for 54 datagrams). The acknowledgement-only count and the datagram count are already in the platform's range, so a coalesced receive was not demanded.

**How it was counted.** `probe quic-cell`, 8 seconds, warmup 20, three windows, managed then platform, loopback ephemeral ports. `TITANIUM_UDP_OFFLOAD` and `TITANIUM_MANAGED_AESGCM` unset. The before tree is `6ba4da5af`. The after tree is `615bce74e`. Figures below are the median of the three windows. Datagrams are the stack's sent-datagram counter, which matches the system UDP counter on Windows and macOS; on Linux the system counter is the GSO datagram, about 14, and the stack counter is the one compared. `receive-from` is the new non-blocking read and did not exist on the before tree. linuxmini's `recvmsg`/`recvmmsg` tracepoints were not readable (`perf` has no permission to the tracefs), so that split is the managed counter: `receive-from` stays 0, which is the Linux batch path not being replaced.

| Per 64 KiB transfer | Windows before | Windows after | macOS before | macOS after | linuxmini before | linuxmini after |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Wall, µs, three windows | 715.5, 714.9, 709.0 | 474.6, 470.9, 462.3 | 821.0, 811.2, 825.8 | 579.0, 569.0, 578.8 | 141.6, 145.6, 138.3 | 629.3, 194.4, 159.2 |
| **Wall median** | **714.9** | **470.9 (−34%)** | **821.0** | **578.8 (−29%)** | **141.6** | **159.2 on the cleanest window; operation median 136.3 against 134.6** |
| **Datagrams sent** | **72.4** | **54.5** | **72.4** | **50.3** | **54.1** | **54.6** |
| **ACK-only datagrams** | **24.1** | **6.2** | **24.2** | **2.1** | **5.7** | **5.7** |
| Receive calls | async, one per datagram | `ReceiveFrom` 41.0, empty stops 12.5 | async, one per datagram | `ReceiveFrom` 45.2, empty stops 6.0 | existing `recvmmsg` | `receive-from` 0 |
| Allocation, bytes | 66,463 | 66,355 | 76,822 | 73,477 | 66,285 | 67,405 on the cleanest window |
| Platform datagrams, same session | 56.9 | 56.9 | 57.8 | 57.7 | system 14.9 (GSO) | system 14.6 (GSO) |
| Platform wall, µs | 455.8 | 457.9 | 397.0 | 396.4 | 115.5 | 115.8 |

The drain took on both machines where it was missing. Windows acknowledgement-only datagrams fell from 24.1 to 6.2, inside the platform's 6 to 9.7, and datagrams from 72.4 to 54.5 against the platform's 56.9. macOS fell from 24.2 to 2.1, and datagrams from 72.4 to 50.3 against 57.7. macOS is below the platform's acknowledgement count because the socket held the whole burst, the listener woke twice, and each wake released one acknowledgement for the packets it had held; the threshold is still two, and a batch of one still does not send. linuxmini was already on the batch path. Its acknowledgement-only count stayed 5.7 and its operation median stayed 136.3 µs against 134.6. Two of the three after windows carry a heavy tail (means 629 and 194 against operation medians 148 and 130), the same shape as a loaded window, and the load average rose from 0.44 to 2.85 during the run; the cleanest window is the one in the table. All 12 linuxmini CPUs read `powersave` before the before run and again before this one (`not_powersave=0` both times).

**Windows Tier 2**, this PC, `615bce74e`'s parent drain (the macOS poll branch is not taken on Windows). Three BenchmarkDotNet launches of `QuicHandshakeBenchmarks`, `QuicSmallFlowBenchmarks`, and `QuicBulkBenchmarks` through the apphost, `TITANIUM_QUIC_PLATFORM_LISTENER=1`, the other two switches unset. All three launches exited 0. The figure is the median of the three launch medians. Ratio is platform divided by managed.

| Cell | Platform | Managed | Ratio | Allocated, managed | Allocated, platform |
| --- | ---: | ---: | ---: | ---: | ---: |
| Handshake | 5.602 ms | 3.002 ms | **1.87** | 112.4 KB | 105.7 KB |
| 100-byte | 94.15 µs | 79.91 µs | **1.18** | 64.61 KB | 65.05 KB |
| Bulk 64 KiB | 344.7 µs | 349.0 µs | **0.988** | 64.83 KB | 66.31 KB |

Launch medians, bulk: platform 339.0, 344.7, 360.7 and managed 344.9, 349.0, 387.8. Handshake managed 3.005, 2.945, 3.002 ms. 100-byte managed 85.26, 72.08, 79.91 µs. The stale Windows bulk row was 0.408 (managed 570.1 µs against platform 232.6 µs) and predated the path-MTU fix. This session's pair is the row above. The paired probe, same machine, before this change against after, is the 714.9 to 470.9 µs (−34%) and the 24.1 to 6.2 acknowledgement-only datagrams.

**Decision.** Kept. Bulk is down 34% on Windows and 29% on macOS in the paired probe, past the 3% bar, and the Tier 2 bulk ratio is 0.988 with managed allocation below the platform. The handshake and the 100-byte cell are faster than the platform in the same three launches (ratios 1.87 and 1.18), and the handshake median of 3.002 ms sits on the earlier Windows reading of about 3.0 ms. linuxmini's acknowledgement count and operation median did not move. No revert.

## Step 2: macOS cipher default and Arm64 header protection

**Label: datapath, fingerprint-neutral. Both commits kept.** No transport parameter, connection id, Initial size, or acknowledgement-frequency change. The acknowledgement threshold stays 2. `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount`, and `OperationsPerInvoke` were not touched. The Inspector default was not flipped.

**Commit `1feff9ebe`, the cipher default.** `QuicManagedAesGcm.ManagedByDefault` is now `OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()`. FIPS stays the first check in `PolicyAllows` and is hard: FIPS forces the platform `AesGcm` on every OS, ahead of the platform default and ahead of `TITANIUM_MANAGED_AESGCM`. The switch is still a two-way override. The policy test asserts Linux managed, macOS managed, Windows platform, FIPS forcing platform on all three with the switch on, the switch forcing managed on Windows, the switch forcing platform on Linux and macOS, and an unsupported CPU forcing platform.

**Commit `144684172`, Arm64 header protection.** `QuicAesBlock` encrypts one block with `System.Runtime.Intrinsics.Arm.Aes` and `AdvSimd` when those instructions exist: ten `AESE`, nine `AESMC`, one `EOR`, unrolled, no table and no branch on the key or the block. The round keys are `QuicManagedAesGcm.WriteArmRoundKeys`, the same `AESE` SubWord schedule the managed cipher already had, not a second one. x86 stays on AES-NI. A CPU without the instructions still takes `Aes.EncryptEcb`. Header protection still computes one mask per seal and one per open. `ArmPathMatchesTheFallbackMaskOnRandomKeysAndBlocks` compares that mask to `Aes.EncryptEcb` over 2,000 random keys and blocks, and it ran on macmini, where Arm64 executes.

**Method.** macmini, Apple M1, arm64, native `~/.dotnet/dotnet` (Mach-O, never the Homebrew bash wrapper). `DYLD_LIBRARY_PATH=/opt/homebrew/lib` on each measured launch only. `QuicListener.IsSupported` was false without that variable (`NotSupportedReason=Unable to load MsQuic library version '2'`) and true with it (`MsQuicApi.Version=2.6.4.0`, `libmsquic.dylib 2.6.4.0`, `UsesSChannelBackend=False`). Each commit was measured from its own detached worktree. The probe is `probe quic-cell managed` and `platform`, 8 seconds, warmup 20, three windows, arms alternated. `TITANIUM_MANAGED_AESGCM` and `TITANIUM_UDP_OFFLOAD` unset, so the managed arm is the new macOS default. The starting point is the F5b probe: managed 578.8 µs, platform 396.4 µs, ratio 0.685.

| | Cipher `1feff9ebe` | Header `144684172` |
| --- | ---: | ---: |
| Managed wall, three windows, µs | 520.6, 369.2, 376.7 | 362.0, 353.2, 351.5 |
| **Managed wall median** | **376.7** | **353.2** |
| Platform wall median | 397.6 (397.1, 399.4, 397.6) | 398.5 (392.6, 403.9, 398.5) |
| **Probe bulk ratio, platform / managed** | **1.055** | **1.128** |
| Datagrams sent, managed | 51.1 | 50.8 |
| ACK-only, managed | 2.4 | 2.4 |
| Allocation, bytes, managed | 73,826 | 66,316 |
| AEAD µs / transfer, managed | 46.9 | 47.4 |

The first cipher window (520.6 µs) started with a 1-minute load of 21, left over from the build. The median drops it. The platform cell in that same window was 397.1 µs, and every platform window sits on the F5b platform reading of 396.4, so the anchor did not move. Datagrams stay about 51 against the platform's 57.8, and ACK-only stays 2.4 against the F5b 2.1. The wire did not change.

**The 156 µs materialized, and it was larger on this cell.** Managed wall fell 578.8 → 376.7 µs, **202 µs**, against a platform cell that stayed at 397 µs. The ratio went from 0.685 to 1.055. `probe gcm-micro` on the same builds, decrypt then encrypt, managed / platform: cipher commit 0.430 / 3.083 µs and 0.362 / 2.814 µs; header commit 0.430 / 3.122 µs and 0.362 / 2.822 µs. The fresh protector was `QuicManagedAesGcm` with `policy-enabled=True`, which is the new default and not the switch.

**The 84.8 µs did not.** Header protection moved the same cell from 376.7 to 353.2 µs, **23.5 µs**. E1 priced 84.8 µs on the pre-F5b transfer (145 masks at 585 ns, serialized inside CommonCrypto). F5b had already cut the mask count to about 102 (50.8 seals and 50.8 opens), and a same-session single-thread `Aes.EncryptEcb` cost 298 ns, which is about 30 µs for those 102 masks. The Arm sequence measured 1.67 ns per block in that same process, **0.17 µs per transfer** for 101.5 masks. The wall gave back the ~23 µs that was still there. The masks match `Aes.EncryptEcb`, which the macmini test ran.

**macmini Tier 2**, tree `144684172`, three BenchmarkDotNet launches of the three QUIC cells, both arms, `TITANIUM_QUIC_PLATFORM_LISTENER=1`, the other switches unset. Load at the first launch was 1.56. All three launches exited 0. The figure is the median of the three launch medians. Ratio is platform divided by managed. macOS has no cpufreq governor; the powersave check is the linuxmini one below.

| Cell | Platform | Managed | Ratio | Allocated, managed | Allocated, platform |
| --- | ---: | ---: | ---: | ---: | ---: |
| Handshake | 1.678 ms | 1.799 ms | **0.933** | 170.2 KB | 117.0 KB |
| 100-byte | 112.3 µs | 94.02 µs | **1.19** | 64.63 KB | 65.07 KB |
| Bulk 64 KiB | 463.7 µs | 442.3 µs | **1.048** | 64.77 KB | 66.24 KB |

Launch medians, bulk: platform 457.4, 512.2, 463.7 and managed 442.3, 439.6, 442.3. Handshake platform 1.678, 1.669, 1.679 ms and managed 1.799, 1.812, 1.792 ms. 100-byte platform 112.28, 111.53, 115.53 µs and managed 93.84, 94.02, 95.52 µs. The bulk ratio against the 0.685 probe starting point is 1.048. Launch 1's 99.9% intervals for the handshake overlap (platform 1.645 to 1.707 ms, managed 1.683 to 1.890 ms), so the 0.933 handshake ratio is not claimed as a regression. Managed bulk allocation is under the platform.

**Unit gate.** `Titanium.Quic.Tests` Release, `TestCategory!=Slow&TestCategory!=Perf`, one run at a time, `TITANIUM_UDP_OFFLOAD` unset and then `=0`. Windows 251 passed and 0 failed, both runs, on the final tree. linuxmini 251 passed and 0 failed, both runs, at `144684172` in a detached worktree (the shared checkout was not checked out, reset, or cleaned). macmini 250 passed and 1 skipped (`APlatformClientReachesTheManagedListener`, the platform listener switch was unset), both runs, and the Arm mask test executed there.

### F5b Linux sanity, idle

**The 629 µs tail is real. Flag it for Step 4b. Not fixed here.** linuxmini, all 12 CPUs `powersave` before and after, load under 1.0 at the start of every window (0.99, 0.96, 0.93, 0.94, 0.97, 0.97). Three windows of `probe quic-cell managed 8 20 0 0`, interleaved, `6ba4da5af` against `b2149b628`, each in its own detached worktree. The shared checkout stayed at `b2149b628`.

| | `6ba4da5af` | `b2149b628` |
| --- | ---: | ---: |
| Wall, µs | 142.6, 143.4, 140.0 | 377.5, 529.6, 195.9 |
| Operation median, µs | 136.9, 136.5, 135.6 | 148.1, 145.1, 129.0 |
| Allocation, bytes | 66,293, 66,295, 66,268 | 73,935, 74,805, 69,445 |
| ACK-only | 5.8, 5.6, 5.8 | 5.8, 6.0, 5.8 |
| Datagrams sent (stack) | 54.1, 54.0, 54.1 | 56.3, 56.6, 55.0 |

The before windows keep the mean within 7 µs of the median, including the window whose load rose to 1.83 while it ran. Every after window, started under load 1.0, has a mean far above its median. That is the same tail F5b recorded (629 and 194 against operation medians near 140), and it is not the load spike: the before tree on the same machine, interleaved, does not have it. Allocation is higher in every after window (median 73,935 against 66,293, more than the +1.1 KB of the original cleanest window). `receive-from` stayed 0, so Linux is still on `recvmmsg`. Client wakes fell (5.9 before, 4.8 to 5.3 after), which is `RunClientAsync` now calling `DatagramPending` and `ReceiveQueued` and draining a batch. The acknowledgement count did not move. Step 4b should look at that client drain on Linux. It was not changed in this step.

**Decision.** Kept, both commits. The cipher default is worth 202 µs per 64 KiB transfer on the post-F5b cell and takes the probe ratio from 0.685 to 1.055, with the platform cell unchanged at 397 µs. The Arm64 header path is worth 23.5 µs on that cell, not the pre-F5b 84.8 µs, and the mask matches the fallback. Tier 2 bulk is 1.048. No revert.

## Linux client drain: the readiness probe

**Label: datapath, fingerprint-neutral.** No transport parameter, connection id, Initial size, or acknowledgement-frequency change. The acknowledgement threshold stays 2. `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount`, and `OperationsPerInvoke` were not touched.

**The mechanism.** On Linux the client socket is already on `UDP_GRO` and `recvmmsg`. `ReceiveAsync` peeks, then `TakeOne` reads the queued messages into the batch and returns one datagram. Anything left in that batch comes back from the next `ReceiveAsync` with no system call. The listener uses the same batch and calls `ReceiveQueued` only when that read has already completed with datagrams in hand. F5b's client loop, on every wake, called `DatagramPending` first. On Linux that property evaluates `Socket.Available`, which is `ioctl(FIONREAD)`, before it looks at the batch. `FIONREAD` takes the UDP receive-queue lock. That lock is the one the GRO softirq needs to flush a coalesced skb, so a few percent of wakes stall for milliseconds. The operation median and the p95, which are the wakes that did not stall, got slightly faster, and the mean of the window was pulled up by the stall. That is a tail on the cell, paid at setup of the wake, while the per-datagram work got cheaper. The same probe is what allocated the extra 3 to 8 KB: a wake whose ioctl said the kernel queue was non-empty rented a batch and issued another `recvmmsg` for datagrams the coalesced read had already taken or that were still being coalesced. The acknowledgement count did not move (5.7 to 5.8), so the probe was not coalescing acknowledgements. The listener had already done that. Windows and macOS have no GRO batch, `ReceiveQueued` used to return 0 there, and `Available` / `Poll` is the only non-blocking signal they have. That signal is what took Windows bulk from 0.408 to 0.988 and macOS to 1.048.

**The fix, and why this shape.** `RunClientAsync` still drains on Windows and macOS through `DatagramPending`, the same call as before. `OperatingSystem.IsLinux` is a constant to the JIT, so those two builds keep that call. On Linux the loop drains only `LinuxBatchPending`: datagrams `recvmmsg` has already placed in the batch. That handoff does not probe the socket, does not rent a batch, and does not wait. Gating the whole client drain off would also drop that handoff. The handoff is the listener's own batch read and it is free; the cost was the kernel probe on the wakes whose batch was already empty. In this cell the batch is usually empty after the waking read, which is why client wakes go back to 5.9.

**linuxmini, after.** All 12 CPUs `powersave` (`not_powersave=0`) before the work (1-minute load 0.12) and again before the windows below. The recorded windows waited until the 1-minute load was 0.99, then ran three `probe quic-cell managed 8 20 0 0` in a detached worktree. The shared checkout was not checked out, reset, or cleaned. The probe itself then lifted the load (1.63 and 2.30 at the start of the second and third windows), the same way the baseline's own windows did.

| | Baseline `6ba4da5af` | Regressed `b2149b628` | This fix, idle |
| --- | ---: | ---: | ---: |
| Wall, µs | 142.6, 143.4, 140.0 | 377.5, 529.6, 195.9 | **146.9, 146.8, 147.1** |
| Operation median, µs | 136.9, 136.5, 135.6 | 148.1, 145.1, 129.0 | 140.6, 140.7, 140.7 |
| Operation p95, µs | 185.9 on the clean cell | 174.3 where the median had improved | **194.3, 193.6, 198.0** |
| Allocation, bytes | 66,293, 66,295, 66,268 | 73,935, 74,805, 69,445 | **66,310, 66,293, 66,306** |
| Thread-pool items |  |  | 31.4, 31.2, 31.2 |
| Client wakes | 5.9 | 4.8 to 5.3 | 5.9, 5.8, 5.9 |
| ACK-only | 5.8, 5.6, 5.8 | 5.8, 6.0, 5.8 | 5.7, 5.7, 5.7 |
| Datagrams sent (stack) | 54.1, 54.0, 54.1 | 56.3, 56.6, 55.0 | 54.1, 54.0, 54.1 |

**Tails.** None. Every idle window keeps the mean within 7 µs of its median (146.9 against 140.6, 146.8 against 140.7, 147.1 against 140.7). The regressed windows were 377, 530 and 196 against medians near 140. A second trio, started while the load was already 1.73, 2.07 and 2.52, read 143.6, 144.3 and 140.5 µs with medians 136.9, 138.0 and 134.0, p95 190.6, 195.5 and 187.5, and allocation 66,305, 66,288 and 66,296. Same shape under load: the mean stays on the median. The ten hottest threads on the first idle window span 67.6 to 88.3 µs per transfer, and the other windows sit in that same band. `receive-from` stayed 0, so Linux is still on `recvmmsg`.

**Windows and macOS, same build, F5b intact.** One `probe quic-cell` per arm, 8 seconds, warmup 20. Ratio is platform / managed.

| | Managed µs | Platform µs | Ratio | What shows the drain is still the F5b drain |
| --- | ---: | ---: | ---: | --- |
| Windows, this PC, `TITANIUM_QUIC_PLATFORM_LISTENER=1` on the platform arm | 426.3 | 446.5 | **1.047** | `receive-from` 40.4 and 13.4 empty stops, ACK-only 6.9, stack datagrams 55.2 against the platform's 56.9. F5b recorded 41.0 / 12.5, ACK-only 6.2, datagrams 54.5 against 56.9. |
| macOS, `DYLD_LIBRARY_PATH=/opt/homebrew/lib` on each launch only, native `~/.dotnet/dotnet` | 353.2 | 391.8 | **1.109** | `QuicListener.IsSupported=True`, `MsQuicApi.Version=2.6.4.0`, `libmsquic.dylib 2.6.4.0`, `UsesSChannelBackend=False`. `receive-from` 45.2, ACK-only 2.4, datagrams 50.9 against 57.7. The managed wall is the recorded post-header probe median of 353.2, and F5b's macOS `receive-from` was 45.2. |

Both ratios are above the Tier 2 figures (Windows 0.988, macOS 1.048). The quick probe is a different harness from Tier 2; the wire counts are the check that the drain still runs on those two systems and still does not run as a `ReceiveFrom` loop on Linux.

**Unit gate.** `Titanium.Quic.Tests` Release, `TestCategory!=Slow&TestCategory!=Perf`, one run at a time. Windows 251 passed and 0 failed with `TITANIUM_UDP_OFFLOAD` unset, and 251 passed and 0 failed with it at `0`. linuxmini, in the detached worktree, the same 251 and 251. The shared checkout was not checked out, reset, or cleaned.

**Decision.** Kept. Linux allocation is back at 66.3 KB and the mean sits on the median in every window, including the windows that started under load. Windows and macOS still take the queued drain. No revert.

## Step 3: per-call AES-GCM, measured and reverted

**Label: datapath, fingerprint-neutral. Reverted.** No transport parameter, connection id, Initial size, or acknowledgement-frequency change. The acknowledgement threshold stays 2. `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount`, and `OperationsPerInvoke` were not touched. `ManagedByDefault` was not flipped: managed stays off on Windows. The attempt is commit `7a71b410`. This section's commit reverts it. Ratio is platform divided by managed.

The four changes were measured as one cipher, after a Windows check that picked the width. The round keys became an `[InlineArray(11)]` field of the cipher instead of a separate `Vector128<byte>[]`. GHASH became a three-product Karatsuba and the Gueron-Kounavis reduction (two carry-less multiplies by the public constant `0xC200000000000000`), and `Pclmulqdq.V256` computes two products at a time on the hot path. `Pclmulqdq.V512` compiles and is supported on linuxmini and this PC; it is not the hot path. `Aes.V256` and `Aes.V512` were not used: .NET 10 does not expose them. AES stays the counted four-block `Vector128` loop, AES-NI on x86 and `AESE` on Arm64. The counter is stored little endian in the last four bytes, incremented with an add of lane 3, and turned big endian with one fixed shuffle of those four bytes. Decrypt issues the unreduced GHASH products before the AES rounds, because the ciphertext is already in hand. `BulkEncrypt` and `BulkDecrypt` stay `[NoInlining]`. The disassembly of the loop showed `EncryptBlocks`, the product, and the reduction inlined into it, and no call inside it. Inlining that loop into `Crypt` is the shape that previously made a 1440-byte open about ten times slower, so `Bulk` was not inlined into `Crypt`.

**What each change bought.** The inline keys remove one indirection per round and the heap array from `Create`. They do not show up in the cells: the 64 KiB transfer stayed at 66.3 KB, and the handshake stayed near 169 KB against the platform's 117 KB, so two key schedules are not the 53 KB handshake gap. The wide multiply was tried at 512 bits first. On this Zen 4 the 512-bit product lowers to two 256-bit multiplies plus a spill of both vectors on every 64-byte chunk, and Windows decrypt went from 0.515 µs to 0.567 µs. The hot path is two `V256` Karatsuba products, and `V512` remains in `VerifyWideGhashMatchesScalar`. A hand-unrolled nine-round AES form was compiled and then removed: Windows decrypt went from 0.515 µs to 0.531 µs, and the counted loop is what the numbers below measure. With that shape, Linux decrypt got slower (0.359 µs to 0.380 µs) and Windows decrypt did not move (0.515 µs). The old sixteen scalar products sit behind four-wide AES, and AES is the long pole, so fewer GHASH multiplies did not shorten the call. Encrypt and decrypt stayed within a few hundredths of a microsecond on every OS, so issuing GHASH before AES on decrypt did not show a separate win. `[SkipLocalsInit]` is on `Decrypt`, `Crypt`, both bulk methods, and the counter setup, and only where every stack slot is written before it is read. That needs `AllowUnsafeBlocks` on `Titanium.Quic`. The assembly still has no pointer code, and `BannedSymbols.txt` still forbids P/Invoke. Both left with the revert.

**`probe gcm-micro`, 1440-byte payload, 21-byte associated data, managed / platform.** linuxmini had all 12 CPUs on `powersave` (`not_powersave=0`) for these windows and again after the bulk windows. This PC is the same Ryzen 5 7640HS. macmini is the Apple M1, native `~/.dotnet/dotnet` (Mach-O arm64), `DYLD_LIBRARY_PATH=/opt/homebrew/lib` on the launch only.

| | Decrypt before | Decrypt after | Encrypt before | Encrypt after |
| --- | ---: | ---: | ---: | ---: |
| linuxmini | 0.359 / 0.597 | 0.380 / 0.706 | 0.376 / 0.592 | 0.370 / 0.707 |
| Windows | 0.515 / 0.376 | 0.515 / 0.366 | 0.543 / 0.372 | 0.529 / 0.355 |
| macmini | 0.434 / 3.106 | 0.422 / 3.088 | 0.367 / 2.836 | 0.357 / 2.816 |

The Linux platform side moved (0.597 to 0.706), so the managed microseconds are the comparison: decrypt slower by 0.021 µs, encrypt flat. macOS decrypt is 0.012 µs faster, which cannot move a 1.8 ms handshake. Windows managed does not beat `BCrypt` (0.515 against 0.366). That is recorded as an option only. `ManagedByDefault` stays false on Windows.

**linuxmini in-packet AEAD.** `probe quic-cell managed 8 20 0 0`, three windows, the old tree and the new tree alternating, both detached worktrees. The shared checkout was not checked out, reset, or cleaned. µs/call is `aead-us` divided by seals plus opens. G1a's 0.493 µs was a different session. The same-session old median is 0.457 µs/call.

| | Old | New |
| --- | ---: | ---: |
| Wall, µs | 142.9, 168.6, 155.1 | 226.7, 162.1, 155.2 |
| AEAD µs/call | 0.431, 0.457, 0.460 | 0.496, 0.470, 0.453 |
| **Median µs/call** | **0.457** | **0.470** |
| Allocation, bytes | 66,266, 66,346, 66,328 | 66,350, 66,300, 66,333 |

The first new window is a loaded tail (wall 226.7 µs, and the load was 6.82 after it). The third windows match on the wall (155.1 against 155.2) and the call is 0.460 against 0.453. The median went from 0.457 to 0.470. That is not a cut. Allocation did not move.

**linuxmini Tier 1 bulk, the new tree.** `probe quic-loop`, 6 seconds, three windows, managed then platform, `TITANIUM_QUIC_PLATFORM_LISTENER=1` on the platform arm. Load at the starts was 1.97, 2.43 and 3.20.

| Window | Managed µs | Platform µs | Ratio | Managed bytes |
| --- | ---: | ---: | ---: | ---: |
| 1 | 161.5 | 134.8 | 0.835 | 66,291 |
| 2 | 154.1 | 126.3 | 0.820 | 66,277 |
| 3 | 146.6 | 126.4 | 0.862 | 66,272 |

The median of the three ratios is **0.835**, against the open cell **0.834**. A 3% move would have taken the ratio to about 0.859, and one window at 0.862 does not do that: the managed time and the platform time both fell together as the run went on. Allocation stayed 66.3 KB. The bulk bar is not cleared.

**macmini handshake.** Three BenchmarkDotNet launches of `QuicHandshakeBenchmarks` only, `TITANIUM_QUIC_PLATFORM_LISTENER=1`, `DYLD_LIBRARY_PATH=/opt/homebrew/lib` on each launch. `QuicListener.IsSupported` was false without that variable and true with it, in the same native `dotnet`. Load at the three launches was 1.74, 1.85 and 1.88. The figure is the median of the three launch medians, which is how the 0.933 cell was taken.

| Launch | Platform median | Managed median | Managed allocated |
| --- | ---: | ---: | ---: |
| 1 | 1.695 ms | 1.728 ms | 168.97 KB |
| 2 | 1.696 ms | 1.762 ms | 181.15 KB |
| 3 | 1.682 ms | 1.787 ms | 147.79 KB |

Platform median of medians 1.695 ms, managed 1.762 ms, ratio **0.962**. The platform allocation is 117.02 KB on every launch. The median of the three launch means is 1.719 ms and 1.763 ms, ratio 0.975. The open cell is 0.933 (managed 1.799 ms, 170.2 KB against 117.0 KB). Neither reading reaches 0.98, and the allocation did not come down: the median managed allocation is 168.97 KB. The 0.012 µs micro gain is not a handshake recovery.

**Correctness, on the attempt, before the revert.** `QuicManagedAesGcmTests` is the NIST cases, the full Wycheproof AES-GCM set, every length from 0 to 300, and a new test that checks the 256-bit and 512-bit products against the scalar Karatsuba product and then checks long buffers (64, 65, 128, 1440, 4096) against platform `AesGcm`, including an in-place decrypt. 8 passed and 0 failed on Windows, on linuxmini, and on macmini. On macmini the test asserts `Arm.Aes` and `Arm.AdvSimd` and fails if they are missing, so the Arm64 path executed; it was not a compile-only check. `probe gcm-micro` printed that the managed cipher and the platform cipher agreed on the sealed and opened bytes on all three systems. Constant-time review, also in the message of `7a71b410`: every instruction that touches the key, the keystream, the hash key or the data is AESENC, AESENCLAST, AESKEYGENASSIST, AESE, AESMC, PCLMULQDQ, VPCLMULQDQ or PMULL, a fixed lane shuffle, a lane shift, an add of the public counter, or an XOR. None of them depends on the operand. There is no table and no branch or loop bound that depends on the key, the nonce or the data. Loop bounds are the public lengths, and the 128/256/512-bit multiply choice is a CPU feature. The reduction multiplies by the public constant `0xC200000000000000`. The byte reversal and the counter-word reversal are fixed shuffles. On Arm the key schedule takes SubWord from AESE. The tag compare is `CryptographicOperations.FixedTimeEquals`, and a failed tag clears the plaintext. The round keys and the hash-key powers live in the object and `Dispose` clears them. `SkipLocalsInit` is only where every stack slot is written before it is read. No test was weakened. The revert is the speed bar, not a failing test.

**Unit gate, the reverted tree.** `Titanium.Quic.Tests` Release, `TestCategory!=Slow&TestCategory!=Perf`, one run at a time, `TITANIUM_UDP_OFFLOAD` unset and then `=0`. Windows 251 passed and 0 failed, both runs. linuxmini 251 passed and 0 failed, both runs, in the shared checkout at `087a03be8` (clean; not checked out, reset, or cleaned). macmini 251 passed and 0 failed, both runs, native `dotnet`, `DYLD_LIBRARY_PATH=/opt/homebrew/lib` so MsQuic loaded. The product code of the revert is that tree; this commit only adds this section.

**Decision.** Reverted. The in-packet call did not get cheaper (0.457 µs to 0.470 µs in the same session), linuxmini bulk stayed at 0.835 against 0.834, and the macOS handshake stayed under 0.98 (0.962 on the launch medians, 0.975 on the launch means) with the allocation still near 169 KB. Windows managed does not beat `BCrypt`, so the Windows default stays the platform cipher.

## Step 4a: the Linux non-AEAD send path (kept)

**Label: datapath, fingerprint-neutral. Kept.** No transport parameter, connection id, Initial size, or acknowledgement-frequency change. The acknowledgement threshold stays 2, and the every-fourth acknowledgement stays behind its off-by-default switch. `QuicManagedAesGcm` was not touched (Step 3 stays reverted). `QuicPacketProtector.Decrypt` was not touched. `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount`, and `OperationsPerInvoke` were not touched. Parent is `352076b32`. The five changes were measured as one commit, because they share the send loop. None was dropped.

**What each change is.** A steady-state 1-RTT STREAM packet whose payload is at least 512 bytes, on the current path, with no probe, no path-MTU probe, and congestion accounting on, is sealed straight into a connection-lifetime 128 KiB flight buffer and the drain emits a slice of that buffer. That removes the per-packet `ArrayPool` rent and return, the copy from the staged buffer into the 64 KiB drain buffer, and the `RemoveAt(0)` shift of the staged list: retiring the front packet advances a head index and drops the slot. A full buffer, a buffer another flush is still sending, or any packet outside that shape falls back to the rented packet, so a handshake FIN and a 100-byte write stay on the old path and do not allocate the flight buffer. The retransmission payload is still copied. `PollTransmit` still copies into the caller's span and never returns a shared buffer. The frame scratch is cleared once, for the high-water length of that `StageReady` pass, instead of once per packet before the bytes are overwritten. `FlushAsync` looks for staged packets or ready stream bytes before it rents anything, and an empty flush returns without the 64 KiB drain buffer or the slice array. The 64 KiB copy buffer is rented only when a selected packet is not in the flight buffer. The slice array is cleared for the used prefix and returned without clearing the whole array. `TimeProvider.System.GetUtcNow` and `StageReady` run once per drain batch. A connection closed by a stateless reset or an idle timeout returns before `StageReady`, which is what `PollTransmit` already did: staging and then refusing to send would have consumed stream bytes. `RemoveAcked` compacts `_flight[space]` in one forward pass. The flight is appended in packet-number order and losses are removed from the back, so the acknowledged packets are already sorted and `newly.Sort` is gone. `OnAcked` still sees them in ascending order. A connection with one path resolves it with one `Equals`. `UdpSocketTransport.EndpointFor` keeps the last IPv4 peer in a lock-free field and compares the live port and the four address bytes, so an endpoint a caller mutated does not match. A miss still uses the locked eight-slot cache and then publishes that endpoint. There is no extra wrapper object.

**linuxmini Tier 1.** All 12 CPUs on `powersave` (`not_powersave=0`), recorded before the builds and again before each of the four screen scripts. Load was recorded before every window and stayed under 6 (the band that invalidated an earlier run was 14 to 21). The heaviest window started at 4.46. Both arms are detached worktrees of `352076b32`; the after tree has the patch applied. The shared checkout was not checked out, reset, or cleaned. `TITANIUM_UDP_OFFLOAD`, `TITANIUM_MANAGED_AESGCM`, and `TITANIUM_QUIC_PLATFORM_LISTENER` were unset, so the Linux defaults apply. The arms alternated, before then after, three windows. The figure used for the bar is the median of the three windows.

`probe quic-cell managed 8 20 0 0`. Listener datagrams stayed 48.2 on every window, so the data flight on the wire did not change shape. The client sent about half an ACK-only datagram less per transfer (5.9, 5.9, 5.8 against 5.3, 5.2, 5.3) because the flight finishes sooner. The mean stays within 6 µs of the median in every window. The p95 fell, and no window has a tail near 300 µs.

| | Before | After |
| --- | ---: | ---: |
| Wall, µs | 138.3, 144.4, 145.8 | 127.1, 128.3, 132.9 |
| Operation median, µs | 131.7, 138.3, 139.7 | 123.2, 123.5, 128.0 |
| **Median of medians** | **138.3** | **123.5 (−10.7%)** |
| Operation p95, µs | 183.6, 192.8, 189.1 | 157.0, 161.1, 174.5 |
| Allocation, bytes | 66,298, 66,293, 66,293 | 66,264, 66,260, 66,247 |
| Thread-pool items | 31.2, 31.7, 31.4 | 30.3, 30.1, 30.3 |

`probe quic-loop managed bulk 5`, the same alternation. Median 153.9 µs to 136.9 µs (−11.0%). Bytes per op 66,367, 66,377, 66,363 against 66,308, 66,310, 66,300. Thread-pool items 31.4, 32.1, 31.9 against 30.3, 30.7, 30.1.

`probe quic-loop managed small 5`. Median 24.1 µs to 23.7 µs (−1.7%, a gain). The three after windows are 23.7, 23.7, 23.7 against 23.8, 24.1, 24.5. Allocation stayed 66,130 bytes. Thread-pool items stayed 6.1 (one after window printed 6.0).

`probe quic-handshake managed 5`. Median 1,050.3 µs to 1,033.7 µs (−1.6%, a gain). The windows are 1,050.3, 1,046.3, 1,050.8 against 1,054.7, 1,027.5, 1,033.7. The slowest paired window is +0.4%, inside the 1% bar. Allocation 157,269, 155,607, 155,647 against 156,553, 154,055, 154,891. Thread-pool items 88.0, 87.0, 86.0 against 89.8, 87.5, 88.0.

**Unit gate.** `Titanium.Quic.Tests` Release, `TestCategory!=Slow&TestCategory!=Perf`, one run at a time. Windows 251 passed and 0 failed with `TITANIUM_UDP_OFFLOAD` unset, and 251 passed and 0 failed with it at `0`. linuxmini, in the detached after worktree, the same 251 and 251. Named and inside that run: `ADroppedPacketIsRetransmitted`, `ADroppedDatagramIsRetransmittedAndTheHandshakeCompletes`, `TwoPeersSendingAtOnceKeepTheirOwnBytes`, `OneBusyPeerDoesNotStarveAnotherOnTheSameListener`, `TheHandshakeTimerStillFiresWhileAnotherPeerKeepsTheSocketBusy`, `APeerThatRebindsItsSourceAddressKeepsItsConnection`, `TheLossTimerAdvancesPastNow`, `TheProbeTimerAdvancesPastNow`, `TheIdleTimerClearsOnceTheConnectionTimesOut`, and `TheAckPacedTimerAdvancesPastNow`.

**Decision.** Kept. The cell median moved 138.3 µs to 123.5 µs (−10.7%), the p95 moved 189.1 µs to 161.1 µs, and allocation moved 66,293 bytes to 66,260 bytes. The 100-byte cell and the handshake are both slightly faster, and neither paired window regresses by more than 1%. No revert.

## Packet-protection wrappers (reverted)

**Label: datapath, fingerprint-neutral. Reverted.** No transport parameter, connection id, Initial size, or acknowledgement-frequency change. The acknowledgement threshold stays 2, and the every-fourth acknowledgement stays behind its off-by-default switch. `QuicManagedAesGcm` was not edited. `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount`, and `OperationsPerInvoke` were not touched. Parent is `3af85488a`. The attempt is `7082179b0`. This section's commit reverts it. Ratio is platform divided by managed. The bar is the operation-median of `probe quic-cell`, the same statistic as the 123.5 µs baseline.

**What each change removed, and the evidence it was real work.** The AES-128 header-protection block is an unrolled sequence of ten `AESENC` and one `AESENCLAST` (and the same unrolled `AESE`/`AESMC` sequence on Arm64) that returns the block in a `Vector128`. `QuicAesBlock.cs` has no `for` loop. `QuicHeaderProtection.Apply` on that path XORs the first byte and the packet-number bytes from the vector. It does not allocate a 16-byte mask, copy five bytes out of it, or clear that copy. The only `stackalloc byte[16]` left in `QuicPacketProtection.cs` is `Mask`, and `Mask` runs for ChaCha20 and for platform `Aes.EncryptEcb` when `QuicAesBlock` is absent. `Open` reads the 16-byte sample in place: header removal writes the first byte and at most four packet-number bytes, and the sample starts four bytes after the packet number, so the two ranges do not overlap. A grep of `QuicPacketProtector.cs` finds no sample `CopyTo` and no eight-step nonce loop. The nonce is the stored IV prefix and the stored IV tail XOR the packet number, written with two big-endian stores. `OpenFrom` still copies only the header, into a 32-byte stack buffer for every short header (an 8-byte connection id makes that copy 13 bytes) and into the existing 128-byte or heap buffer for a longer header. The bulk caller `TryOpen` already used `OpenFrom`, so the ciphertext was already read in place. The platform cipher's tag-mismatch handler moved to `DecryptWithPlatform`, so the managed call is a straight-line method. On that failure path the platform handler clears `plaintext`, which the caller sizes to the ciphertext. A failed open of a fresh sealed packet now asserts those bytes are zero. The appendix header vectors and the sealed-packet hex asserts still match, so the mask and the ciphertext are byte-identical.

**What was dropped.** The tag compare and the managed plaintext clear stay inside `QuicManagedAesGcm.Decrypt`. That is the cipher, and this stage does not edit it after the Step 3 revert. The protector already passes `plaintext[..cipherLength]`, so the cleared region was already the opened bytes. Fusing the plaintext buffer with the packet buffer was dropped as well: `Seal` already writes the ciphertext into the destination, and `OpenFrom` already reads the ciphertext from the caller's buffer. `AllowUnsafeBlocks` stayed off, so the header scratch is still zeroed by `stackalloc`.

**linuxmini Tier 1.** All 12 CPUs on `powersave` (`not_powersave=0`) before the builds and again after the probes. Load was recorded before every window. It started at 0.42 and climbed to 4.21; it did not enter the 14-to-21 band that invalidated an earlier run. Both arms are detached worktrees of `3af85488a`. The after tree has the patch. The shared checkout was not checked out, reset, or cleaned, and it stayed at `3af85488a`. `TITANIUM_UDP_OFFLOAD`, `TITANIUM_MANAGED_AESGCM`, and `TITANIUM_QUIC_PLATFORM_LISTENER` were unset. The arms alternated, before then after, three windows. The figure used for the bar is the median of the three operation medians.

`probe quic-cell managed 8 20 0 0`. Listener datagrams stayed 48.2. Seals and opens stayed 53.6 to 53.8. `receive-from` stayed 0.

| | Before | After |
| --- | ---: | ---: |
| Wall, µs | 145.3, 140.1, 137.8 | 129.1, 139.8, 134.9 |
| Operation median, µs | 138.2, 133.7, 132.6 | 124.2, 134.0, 130.0 |
| **Median of medians** | **133.7** | **130.0 (−2.8%)** |
| Operation p95, µs | 203.6, 188.5, 180.9 | 165.6, 185.5, 173.7 |
| **Median p95** | **188.5** | **173.7** |
| Allocation, bytes | 66,261, 66,266, 66,260 | 66,282, 66,266, 66,271 |
| Thread-pool items | 29.9, 30.3, 30.0 | 30.2, 30.5, 30.0 |

This session's parent arm measured 133.7 µs, not the historical 123.5 µs. The load was higher than the session that recorded 123.5. The paired change is the comparison, and it is −2.8% on the operation median. The wall median moved 140.1 µs to 134.9 µs (−3.7%). The p95 median moved 188.5 µs to 173.7 µs. Allocation's median moved 66,261 bytes to 66,271 bytes. Thread-pool items moved 30.0 to 30.2.

`probe quic-loop managed bulk 5`, the same alternation. Median 146.2 µs to 140.5 µs (−3.9%). The windows are 140.3, 146.2, 149.2 against 139.4, 147.9, 140.5. Bytes per op 66,337, 66,341, 66,341 against 66,319, 66,336, 66,325.

`probe quic-loop managed small 5`. Median 24.5 µs to 24.9 µs (**+1.6%**). The windows are 24.5, 24.9, 24.4 against 24.9, 25.0, 24.8. Two of the three pairs are slower by more than 1%. Allocation stayed 66,129 bytes.

`probe quic-handshake managed 5`. Median 1,161.6 µs to 1,145.9 µs (−1.4%). The windows are 1,160.1, 1,161.6, 1,188.6 against 1,093.2, 1,149.5, 1,145.9. Allocation 160,939, 159,888, 159,955 against 157,780, 159,599, 157,752.

**Unit gate.** `Titanium.Quic.Tests` Release, `TestCategory!=Slow&TestCategory!=Perf`, one run at a time. Windows 251 passed and 0 failed with `TITANIUM_UDP_OFFLOAD` unset, and 251 passed and 0 failed with it at `0`. linuxmini, in the detached after worktree, the same 251 and 251. Named and inside that run: `ADroppedPacketIsRetransmitted`, `ADroppedDatagramIsRetransmittedAndTheHandshakeCompletes`, `TwoPeersSendingAtOnceKeepTheirOwnBytes`, `OneBusyPeerDoesNotStarveAnotherOnTheSameListener`, `TheHandshakeTimerStillFiresWhileAnotherPeerKeepsTheSocketBusy`, `APeerThatRebindsItsSourceAddressKeepsItsConnection`, `TheLossTimerAdvancesPastNow`, `TheProbeTimerAdvancesPastNow`, `TheIdleTimerClearsOnceTheConnectionTimesOut`, `TheAckPacedTimerAdvancesPastNow`, plus the header-protection tests in `QuicInitialTests` and `QuicAesBlockTests` and the AEAD tests in `QuicManagedAesGcmTests`.

**Decision.** Reverted. The operation median moved 133.7 µs to 130.0 µs (−2.8%), short of 3%, and the 100-byte cell moved 24.5 µs to 24.9 µs (+1.6%), past the 1% bar. The copies the profile attributed to this path were already small next to the cipher and the probe timer inside `Decrypt`. Step 3 is the other revert on this stage. This is the second, and the stage stops.

## Step 4b, part 1: what moved the macOS handshake

**Label: datapath, fingerprint-neutral. The drain gate landed.** No transport parameter, connection id, Initial size, or acknowledgement-frequency change. The acknowledgement threshold stays 2. `QuicManagedAesGcm` was not touched. `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount`, and `OperationsPerInvoke` were not touched. Ratio is platform divided by managed. The three commits were measured in clean detached worktrees on macmini, native `~/.dotnet/dotnet` (Mach-O arm64, SDK 10.0.404), `DYLD_LIBRARY_PATH=/opt/homebrew/lib` on each launch only. `QuicListener.IsSupported` is false without that variable and true with it. `MsQuicApi.Version=2.6.4.0`, `libmsquic.dylib 2.6.4.0`, `UsesSChannelBackend=False`. The shared checkout stayed at `bd5fabeba` and was not checked out, reset, or cleaned.

**BenchmarkDotNet `QuicHandshakeBenchmarks`, three launches each.** The figure is the median of the three launch medians.

| Commit | Platform median | Managed median | Ratio | Managed allocated |
| --- | ---: | ---: | ---: | ---: |
| `cb282f022` (before F5b) | 1.686 ms | 1.643 ms | **1.026** | 204.17 KB |
| `b2149b628` (F5b landed) | 1.677 ms | 1.717 ms | **0.977** | 135.85 KB |
| `3af85488a` (Step 4a) | 1.687 ms | 1.768 ms | **0.954** | 161.08 KB |

Platform allocation stayed 117.03 KB on every launch. The published 1.008 at `cb282f022` and the published 0.933 after Step 2 sit in the same bands as 1.026 and 0.954. Every managed median at F5b is above every managed median at `cb282f022` (+74 µs). Every managed median at `3af85488a` is above every managed median at F5b.

**`probe quic-handshake managed 5`, three windows, the same worktrees.** This is where the datagram and receive-from counts come from. BenchmarkDotNet does not print them. At `cb282f022` the receive-from counter does not exist, because that path does not exist, so the count is 0.

| Commit | µs, three windows (median) | Datagrams sent | Receive-from | Listener wakes | Client wakes | All-thread bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `cb282f022` | 1582.4, 1595.5, 1657.9 (**1595.5**) | 11.05 | 0 | 3.96 | 4.12 | 192 KB |
| `b2149b628` | 1677.9, 1689.6, 1778.5 (**1689.6**) | 10.31 | **4.00** | 2.00 | 1.11 | 147 KB |
| `3af85488a` | 1761.0, 1769.5, 1793.2 (**1769.5**) | 10.70 | **4.00** | 2.00 | 1.04 | 168 KB |

**What the bisect proved.** Two steps, not one. F5b's non-blocking drain does fire on a short handshake: receive-from goes from 0 to 4 per handshake, client wakes from 4.1 to 1.1, listener wakes from 4.0 to 2.0, and the managed median moves 1.643 ms to 1.717 ms (ratio 1.026 to 0.977). It does not add datagrams (11.05 to 10.31) and it cuts managed allocation from 204 KB to 136 KB. The 2 MB batch is pooled, so it is not the steady-state allocation. The further move from F5b to `3af85488a` (1.717 ms to 1.768 ms, allocation 136 KB to 161 KB, ratio 0.977 to 0.954) is the later macOS cipher default and the send-path work, not another drain change. Reversing the cipher would give back the bulk win and is not a small fix, so it was not touched. The 117 KB figure is the platform allocation, which never moved. Managed was already 204 KB at the 1.008 commit.

**The fix.** Windows and macOS do not call `ReceiveQueued` from the client loop or the listener until that socket has taken 16 datagrams of any size. The counter starts at zero on every new socket, a handshake has about five listener datagrams and about four client datagrams, and the drain stays off. A bulk connection crosses 16 during warm-up, and the drain then stays on for the life of the socket. Linux GRO is unchanged: it still waits for 16 consecutive datagrams of at least 1000 bytes. `ReceiveQueued` itself is not gated, so a test that calls it directly still drains. Counting only full-size datagrams was measured and not kept: acknowledgement datagrams are small, so the client socket never armed and the bulk client stopped batching. Counting every datagram arms the client on a bulk run and still leaves the handshake under 16.

**What the fix moved.** macmini `probe quic-handshake managed 5` on the patched tree: 1536.9, 1708.7, 1710.5 µs, median **1708.7** against the `3af85488a` median 1769.5. Receive-from is 0.00 on all three windows. Datagrams sent are 11.06, 11.13, 11.13. Listener wakes are back near 3.9 and client wakes near 4.2, one wake per datagram. Allocation went back up (189.7, 181.0, 182.2 KB), which is the drain's allocation cut being given back on the handshake. That was not the keep bar.

**Bulk did not regress.** Windows, this PC, `probe quic-cell managed 8 20 0 0`, three windows, the patched tree and a clean `bd5fabeba` worktree alternating. Operation median 268.2, 270.5, 274.9 against 272.2, 274.2, 272.4. The medians are 270.5 and 272.4. `receive-from` is 40.6 against 40.5 to 40.6, and client wakes are 6.5 against 6.5, so the drain still runs and the client still batches. macmini, same probe, load 3.5 to 3.8 with the wallpaper extension on the CPU: `receive-from` 44.8, 45.0, 45.0 against 44.9, 45.4, 45.3, client wakes 2.5 against 2.5, listener datagrams 48.2 against 48.3. The wall times on that machine scattered by more than the effect (operation median 422.2, 393.0, 431.6 against 437.9, 345.8, 339.6) while the wire counts matched, so the quiet Windows cell is the regression check.

**Unit gate.** `Titanium.Quic.Tests` Release, `TestCategory!=Slow&TestCategory!=Perf`, one run at a time. Windows 251 passed and 0 failed with `TITANIUM_UDP_OFFLOAD` unset, and 251 passed and 0 failed with it at `0`. linuxmini, on the tree that contains this gate, the same 251 and 251. macmini, detached at this commit, native `dotnet`, `DYLD_LIBRARY_PATH=/opt/homebrew/lib`, the same 251 and 251. The shared checkouts were not checked out, reset, or cleaned. Named and inside those runs: `ADroppedPacketIsRetransmitted`, `ADroppedDatagramIsRetransmittedAndTheHandshakeCompletes`, `TwoPeersSendingAtOnceKeepTheirOwnBytes`, `OneBusyPeerDoesNotStarveAnotherOnTheSameListener`, `TheHandshakeTimerStillFiresWhileAnotherPeerKeepsTheSocketBusy`, `APeerThatRebindsItsSourceAddressKeepsItsConnection`, `TheLossTimerAdvancesPastNow`, `TheProbeTimerAdvancesPastNow`, `TheIdleTimerClearsOnceTheConnectionTimesOut`, and `TheAckPacedTimerAdvancesPastNow`.

## Step 4b, part 2: ThreadPool wake and lock trim (reverted)

**Label: datapath, fingerprint-neutral. Reverted.** No transport parameter, connection id, Initial size, or acknowledgement-threshold change. The acknowledgement threshold stays 2. `QuicManagedAesGcm` was not touched. `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount`, and `OperationsPerInvoke` were not touched. The attempt is `cb26e2305`. This section's commit reverts it. The bar is the operation median of `probe quic-cell` improving at least 3% against the Step 4a figure of 123.5 µs, with the 100-byte cell and the handshake inside 1% and allocation not rising. The plan priced the addressable part at about 1.7 µs. A result under 3% is a revert.

**What the four changes were.** The client loop notifies streams once, and only when bytes became readable or the stream or connection closed or reset. `ManagedQuicStream.ReadOp.Wake` queues with `preferLocal: true` and stays on the ThreadPool. Consecutive queued datagrams for one established session are handled under one session-gate acquisition, including the acknowledgement release. `WriteAsync`, `FlushAsync`, and `SendBatchAsync` return a completed task when `sendmmsg` or a non-blocking `SendTo` finishes immediately, so that path does not build the three async state machines.

**linuxmini Tier 1.** All 12 CPUs on `powersave` (`not_powersave=0`) before the run and again after it. Load was recorded before every window. It started at 0.46 and climbed to 3.99; it did not enter the 14-to-21 band. Both arms are detached worktrees of the drain-gate commit. The after tree has the patch. The shared checkout stayed at `bd5fabeba` and was not checked out, reset, or cleaned. `TITANIUM_UDP_OFFLOAD`, `TITANIUM_MANAGED_AESGCM`, and `TITANIUM_QUIC_PLATFORM_LISTENER` were unset. The arms alternated, before then after, three windows.

`probe quic-cell managed 8 20 0 0`. Listener datagrams stayed 48.2. `receive-from` stayed 0. Reader notifies fell from 17.0 to 6.1, which is the dirty-only wake. Acknowledgement-only datagrams rose from 5.2 to 8.6 on every window, and sent datagrams rose from 53.5 to 56.9. The threshold constant did not change. Releasing the hold at the end of each same-session group is what sent the extra acknowledgements.

| | Before | After |
| --- | ---: | ---: |
| Wall, µs | 150.7, 140.1, 133.0 | 141.1, 136.7, 136.1 |
| Operation median, µs | 138.4, 136.6, 128.9 | 136.0, 132.4, 131.6 |
| **Median of medians** | **136.6** | **132.4** |
| Against 123.5 µs |  | **+7.2%** |
| Operation p95, µs | 218.0, 174.8, 166.6 | 180.8, 172.4, 170.8 |
| **Median p95** | **174.8** | **172.4** |
| Allocation, bytes | 66,286, 66,245, 66,264 | 66,600, 66,580, 66,580 |
| Thread-pool items | 30.0, 30.3, 30.0 | 30.6, 30.3, 30.4 |

This session's parent arm measured 136.6 µs, not the historical 123.5 µs. The paired change is −3.1% (136.6 to 132.4). Against the stated 123.5 µs the after median is 132.4 µs, which is 7.2% slower, not 3% faster. The p95 median moved 174.8 µs to 172.4 µs, against the historical 161.1 µs. Allocation rose on every window (66,264 to 66,580 bytes). Thread-pool items stayed at 30.4 against 30.3. The 1.7 µs the plan priced is the size of the result, and it is under the bar.

`probe quic-loop managed bulk 5`. Median 151.5 µs to 155.6 µs. The windows are 146.3, 155.2, 151.5 against 155.6, 342.3, 153.2. The 342.3 µs window ran at load 3.77 and completed half as many operations. Bytes per op 66,318, 66,340, 66,345 against 66,619, 66,674, 66,652.

`probe quic-loop managed small 5`. Median 26.0 µs to 26.3 µs (**+1.2%**). The windows are 26.0, 26.2, 26.0 against 26.3, 26.3, 25.9. Allocation stayed 66,130 bytes. Thread-pool items stayed 6.0 to 6.1.

`probe quic-handshake managed 5`. Median 1,125.2 µs to 1,098.5 µs (−2.4%, a gain). The windows are 1,109.2, 1,125.2, 1,131.3 against 1,091.4, 1,111.0, 1,098.5. Allocation 159,138, 159,389, 161,387 against 159,368, 159,818, 159,686.

**Unit gate, the attempt, before the revert.** Windows 251 passed and 0 failed with `TITANIUM_UDP_OFFLOAD` unset, and 251 passed and 0 failed with it at `0`. linuxmini, in the detached after worktree, the same 251 and 251. Named and inside that run: `ADroppedPacketIsRetransmitted`, `ADroppedDatagramIsRetransmittedAndTheHandshakeCompletes`, `TwoPeersSendingAtOnceKeepTheirOwnBytes`, `OneBusyPeerDoesNotStarveAnotherOnTheSameListener`, `TheHandshakeTimerStillFiresWhileAnotherPeerKeepsTheSocketBusy`, `APeerThatRebindsItsSourceAddressKeepsItsConnection`, `TheLossTimerAdvancesPastNow`, `TheProbeTimerAdvancesPastNow`, `TheIdleTimerClearsOnceTheConnectionTimesOut`, and `TheAckPacedTimerAdvancesPastNow`.

**Decision.** Reverted. The cell median is 132.4 µs against the required 123.5 µs (+7.2%, and the same-session pair is only −3.1%). The 100-byte cell moved 26.0 µs to 26.3 µs (+1.2%). Allocation rose by about 300 bytes on every bulk window. Thread-pool items stayed at 30.4. The extra acknowledgement datagrams are the wire change that came with the grouped release. The priced 1.7 µs did not clear 3%.

## Step 5: the three-OS Tier 2 verdict

**Measurement and recording only.** No product code, no benchmark configuration, and no test changed in this unit. `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` and `OperationsPerInvoke` are exactly as they were; the bulk cell is still `OperationsPerInvoke = QuicBenchHarness.RepeatedTransfers` (16 back-to-back 64 KiB transfers on one warm connection, reported per transfer), which is the fair cell F1 landed. No soak ran, no 10k sample ran, no Inspector default was flipped, and every socket is a loopback ephemeral port. The measured tree is `0d1bcff01` on `feat/managed-tls-quic-stack`, which is the HEAD that reverts the reader-wake and synchronous-send trim.

**The ratio convention, and it decides the verdict: a ratio is platform divided by managed on every cell, including bulk.** Lower latency is higher throughput, so this direction makes a larger number better everywhere, and the reciprocal is never reported. A cell passes at **0.98 or above**. Because platform/managed above 1.00 is already a pass, the "0.98 to 1.00 with overlapping 99.9% intervals" allowance is not needed for those cells; it is only consulted for a cell that lands between 0.98 and 1.00.

### Method

Three machines, each running its own build of the same commit, three separate BenchmarkDotNet process launches per machine, and every figure is the **median of the three launch medians**. Each launch runs all three official QUIC cells in one process: `QuicHandshakeBenchmarks` (5 handshakes per invocation), `QuicSmallFlowBenchmarks` (50 exchanges per invocation) and `QuicBulkBenchmarks` (16 transfers per invocation). Both arms are measured in every launch; the platform arm needs `TITANIUM_QUIC_PLATFORM_LISTENER=1`, which was set for every launch on all three machines. `TITANIUM_MANAGED_AESGCM` and `TITANIUM_UDP_OFFLOAD` were **unset**, so each managed arm carries its shipped per-OS default: the managed `QuicManagedAesGcm` on Linux and macOS, and the platform `System.Security.Cryptography.AesGcm` on Windows. `TITANIUM_SOAK_SECONDS` and `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` were not set. `TlsBenchmarkConfig` is unchanged (1 warm-up, 10 iterations, `InvocationCount=1`, `UnrollFactor=1`, `LaunchCount=1`), so each launch is ten measured invocations per cell per arm. Nine launches in total (three per machine), all exited 0.

- **Windows**: this PC, AMD Ryzen 5 7640HS, 6 cores and 12 logical processors, Windows 11 build `26300.10075`, .NET 10.0.15 on SDK 10.0.404, `X64 RyuJIT AVX-512F+CD+BW+DQ+VL+VBMI`, concurrent workstation GC, BenchmarkDotNet 0.14.0. Every launch is the apphost `benchmarks\Titanium.Managed.Benchmarks\bin\Release\net10.0\Titanium.Managed.Benchmarks.exe`, which carries the `Titanium.QuicPlatformListen.BenchmarkApphost` allow rule. Both inbound UDP allow rules of group `Titanium managed stack` were confirmed present and enabled before the first launch and were unchanged after the last, with no block rule and no firewall prompt.
- **linuxmini**: AMD Ryzen 5 7640HS, 12 logical and 6 physical cores, Ubuntu 26.04.1 LTS, kernel `7.0.0-44-generic`, .NET 10.0.15 on SDK 10.0.404. `$HOME/.dotnet/dotnet` with `$HOME/.dotnet` on `PATH` and in `DOTNET_ROOT`. Measured in a **separate clean detached worktree** at `0d1bcff01` (`git worktree add --detach`); the shared checkout was never stashed, reset, checked out, or cleaned. **All 12 CPUs read `powersave`** before the builds and again after the last window (`12 powersave`, `not_powersave=0` every time).
- **macmini**: Apple M1, 8 cores, 16 GB, macOS 26.6.2 (`Darwin 25.6.0`), arm64, native `~/.dotnet/dotnet` (Mach-O, SDK 10.0.404, runtime 10.0.15), `Arm64 RyuJIT AdvSIMD`. **`DYLD_LIBRARY_PATH=/opt/homebrew/lib` on each measured launch only**, never in a shell profile, never in the product; the Homebrew `dotnet@10` bash wrapper was not used at all. `QuicListener.IsSupported=True` and `QuicConnection.IsSupported=True` were verified in this exact runtime before any cell was trusted, with `MsQuicApi.Version=2.6.4.0` (`libmsquic.dylib 2.6.4`, Homebrew `libmsquic 2.6.4`) and `UsesSChannelBackend=False`. Also in a separate clean detached worktree at `0d1bcff01`.

### Per-OS results, all three cells, both arms

Latency in the unit BenchmarkDotNet printed; allocation is MemoryDiagnoser bytes allocated per operation on the benchmark thread. Median and p95 are both the **median of the three launch values**. Ratio is **platform / managed**, so higher is better on every row.

**Windows (this PC)**

| Cell | Platform median | Managed median | Ratio | Platform p95 | Managed p95 | Allocated, platform | Allocated, managed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Handshake | 4.456 ms | 2.458 ms | **1.813** | 4.693 ms | 2.507 ms | 105.74 KB | 171.67 KB |
| 100-byte | 80.66 µs | 60.76 µs | **1.328** | 88.59 µs | 67.25 µs | 65.05 KB | 64.61 KB |
| Bulk 64 KiB | 306.1 µs | 310.9 µs | **0.985** | 318.1 µs | 316.2 µs | 66.28 KB | 64.83 KB |

Launch medians, bulk platform 385.2 / 306.1 / 299.2 µs and managed 336.0 / 310.9 / 297.2 µs; the per-launch ratios are 1.146, 0.985 and 1.007. Handshake platform 4.422 / 4.459 / 4.456 ms and managed 2.434 / 2.486 / 2.458 ms. 100-byte platform 80.00 / 88.00 / 80.66 µs and managed 66.74 / 60.26 / 60.76 µs. Launch 1's bulk pair is the loose one: the platform 99.9% interval is [379.153; 391.973] µs and the managed one is [292.323; 373.792] µs, so they do not overlap and launch 1 favours managed, while launches 2 and 3 sit on the median. Host load before each launch was 2.0%, 2.3% and 2.3% of total processor time on 12 logical processors.

**linuxmini**

| Cell | Platform median | Managed median | Ratio | Platform p95 | Managed p95 | Allocated, platform | Allocated, managed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Handshake | 2.482 ms | 1.256 ms | **1.976** | 2.793 ms | 1.336 ms | 108.18 KB | 166.16 KB |
| 100-byte | 42.76 µs | 28.66 µs | **1.492** | 60.83 µs | 33.63 µs | 65.07 KB | 64.60 KB |
| Bulk 64 KiB | 158.7 µs | 197.4 µs | **0.804** | 201.7 µs | 245.2 µs | 66.37 KB | 66.09 KB |

Launch medians, bulk platform 160.1 / 154.0 / 158.7 µs and managed 216.8 / 197.4 / 193.1 µs; the per-launch ratios are 0.738, 0.780 and 0.822, so **all three launches are below 0.90** and this is not a median-of-three artefact. Handshake platform 2.452 / 2.508 / 2.482 ms and managed 1.325 / 1.243 / 1.256 ms. 100-byte platform 66.31 / 42.76 / 40.61 µs (launch 1 is the loose platform window, 66.31 against 42.76 and 40.61) and managed 28.66 / 28.17 / 28.91 µs, which is the tightest cell in the whole campaign. Governor `powersave` on all 12 CPUs before, between and after; one-minute load before the three launches was 0.96, 1.26 and 1.35, and after them 1.43, 1.38 and 1.52.

**macmini**

| Cell | Platform median | Managed median | Ratio | Platform p95 | Managed p95 | Allocated, platform | Allocated, managed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Handshake | 1.672 ms | 1.536 ms | **1.089** | 1.709 ms | 1.555 ms | 117.01 KB | 210.69 KB |
| 100-byte | 112.38 µs | 94.77 µs | **1.186** | 118.94 µs | 104.20 µs | 65.07 KB | 64.63 KB |
| Bulk 64 KiB | 458.9 µs | 443.8 µs | **1.034** | 514.5 µs | 449.5 µs | 66.24 KB | 64.85 KB |

Launch medians, bulk platform 457.4 / 458.9 / 499.9 µs and managed 443.8 / 444.9 / 438.0 µs; the per-launch ratios are 1.031, 1.031 and 1.141, so bulk passes in all three launches independently. Handshake platform 1.672 / 1.678 / 1.668 ms and managed 1.536 / 1.545 / 1.531 ms, the most consistent handshake triple in the campaign. 100-byte platform 112.38 / 111.03 / 116.30 µs and managed 94.77 / 96.27 / 93.52 µs. macOS has no cpufreq governor, so the `powersave` check is the linuxmini one above. Load at the three launches was 2.35, 2.01 and 2.40 (1-minute), and **the run was started only after the load fell**; the first reading was 6.11 from a `WallpaperAerialsExtension` process and no cell was taken at that point, because a previous macmini run was invalidated by load 14 to 21.

### Wire-side ground truth

`probe quic-cell <arm> 8 20 0 0`, three interleaved windows per arm per machine, arms alternated in the same session, both arms on the same machine. Datagrams are the stack's own sent-datagram counter (which matches the system UDP counter on Windows and macOS; on Linux the system counter is the GSO datagram, so the stack counter is the one compared). "ACK-only" is acknowledgement-only datagrams sent per 64 KiB transfer. Allocation is all-thread bytes allocated per transfer, which includes the harness's own 65,536-byte read buffer.

| Per 64 KiB transfer | Windows managed | Windows platform | linuxmini managed | linuxmini platform | macmini managed | macmini platform |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Datagrams sent | 54.9 (stack) | 56.9 (system) | 53.6 (stack), 13.7 (system GSO) | 15.0 (system GSO) | 50.7 (stack) | 57.7 (system) |
| ACK-only datagrams | 6.7 | not counted (managed-only counter) | 5.3 | not counted | 2.4 | not counted |
| Allocated bytes, all threads | 66,342 | 67,870 | 66,275 | 67,506 | 66,328 | 67,700 |
| Wall, µs (operation median) | 274 to 280 | 318 to 324 | 131 to 135 | 118 to 119 | 337 to 340 | 387 to 393 |

The managed and platform datagram counts agree to within about 7 datagrams per transfer on every machine, and the managed count is **not above** the platform's on any of them, which is what a correct implementation should look like after the path-MTU and acknowledgement-drain fixes: Windows 54.9 against 56.9, linuxmini 13.7 kernel datagrams (GSO-coalesced, from 53.6 stack datagrams) against the platform's 15.0, and macOS 50.7 against 57.7. No managed datagram count or size is anomalous, so the ratios are reported as measurements rather than withheld: macOS 50.7 datagrams at an average 1,360 bytes and linuxmini 13.7 kernel datagrams at an average 4,954 bytes are both consistent with GRO/GSO and with the platform's own shape (the platform's Linux average is 4,283 to 4,653 bytes, and its macOS average is 1,202 to 1,203 bytes). On macOS the send-syscall count equals the datagram count (50.7), because `ReceiveQueued` only drains and the send path still issues one call per datagram; on Windows `send-syscalls` is 14.9 to 15.0 for 54.9 datagrams, so the send offload is batching about 3.7 datagrams per call.

Allocation parity is met on the bulk and 100-byte cells on all three machines (managed below platform by 0.04 to 1.47 KB). It is **not** met on the handshake cell, where managed is above platform by 65.9 KB on Windows, 58.0 KB on linuxmini and 93.7 KB on macOS. That is the two AEAD key schedules plus the larger receive batches the managed handshake sets up, and it is not new: the Step 4b record already had the macOS handshake at 210.7 KB against 117.0 KB.

### Comparison against the previously recorded numbers

| Cell | Previous recorded | This run | Change |
| --- | ---: | ---: | --- |
| Windows bulk | 0.988 | **0.985** | flat, inside the run-to-run spread of this cell (per-launch 0.985 to 1.146) |
| macOS bulk | 1.048 | **1.034** | flat to slightly down; still passes |
| macOS 100-byte | 1.208 | **1.186** | flat to slightly down; still passes |
| macOS handshake | 0.933 | **1.089** | **recovered**; the open macOS cell is closed |
| Linux bulk | 0.834 | **0.804** | **slightly worse**, and still the only failing cell |

The two reverts in this unit's ancestry are what the Linux number reflects: `0d1bcff01` reverts the reader-wake and synchronous-send trim, and `e443db528` skips the plain receive drain on a short flight. Neither touched the bulk wire shape (datagrams 53.6 against 53.5, ACK-only 5.3 against 5.2 to 5.3), so Linux bulk sits where the reverted attempt left it and not better. The macOS handshake recovery is the Step 2 cipher default plus the Arm64 header path doing what that unit measured (0.933 → 1.089), and every launch's 99.9% intervals are disjoint even though the ratio is above 1.00: platform [1.618; 1.717], [1.639; 1.715], [1.616; 1.717] ms against managed [1.521; 1.556], [1.526; 1.561], [1.508; 1.558] ms.

### Decision Gate

Applied exactly as written, evaluated per machine, worst machine sets the branch. The gate the plan defines for Step 5 is: all three OSes at or above 0.98 including the macOS handshake and allocation parity → 06c **passes**; any cell in 0.90 to 0.98 (Linux bulk in that band included) → record the numbers and a cheap follow-up is the allowed next step, **no redesign**; any cell below 0.90 → record it and **the work stops there for the user's decision**.

- Windows: handshake 1.813, 100-byte 1.328, bulk 0.985. Bulk is in the 0.98-to-1.00 band and **passes under this unit's convention** because the parity bar is 0.98 and platform/managed 0.985 is at or above it.
- macmini: handshake 1.089, 100-byte 1.186, bulk 1.034. All three pass.
- linuxmini: handshake 1.976, 100-byte 1.492, **bulk 0.804**. Bulk is **below 0.90** on all three launches (0.738, 0.780, 0.822).

**Verdict: the third branch fires. 06c does not pass.** The macOS handshake cell that was open after Step 2 is closed (0.933 → 1.089, disjoint intervals), Windows bulk is at 0.985 and macOS bulk at 1.034, so two of the three machines are closed on every cell. linuxmini bulk is 0.804, which is **below the 0.90 floor**, so the work **stops here for the user's decision** and no redesign is started. Under the plan's stricter wording a Windows bulk of 0.985 would sit in the 0.98-to-1.00 band and need overlapping 99.9% intervals to be called parity; the per-launch ratios there are 1.146, 0.985 and 1.007, so two of three launches are at or above 0.985 and the cell is not the blocker either way. Allocation parity holds on bulk and the 100-byte cell on all three machines and fails on the handshake cell on all three, which is a separate, previously recorded shape.

## Bulk steady-state remeasurement (methodology fix, user-authorized 2026-12-04)

**Measurement and recording only, plus one authorized benchmark-configuration change.** No product source, no `Bulk64KiB()`, no `OperationsPerInvoke`, no benchmark body, and no test changed. The tree measured here is `738854e0f` on `feat/managed-tls-quic-stack`, which is `66121686a` plus the config-only commit described below. No soak ran, no 10k sample ran, and every socket is a loopback ephemeral port.

### The diagnosis, and why this change is legitimate

Step 5 above recorded linuxmini bulk at **0.804**, below the 0.90 floor, and the third branch of the decision gate fired on it. That number was a **measurement artefact of the job, not a property of the stack.**

`TlsBenchmarkConfig` sets `WarmupCount=1` and `InvocationCount=1`. With `OperationsPerInvoke = 16`, one invocation is sixteen back-to-back 64 KiB transfers, which on linuxmini is about 2 ms. BenchmarkDotNet itself warns about that shape: *"minimum observed iteration time is 2.002ms, increase to at least 100ms"*. A run built from 2 ms bursts spends most of its wall clock outside the measured window, and whatever the machine does between bursts — `amd-pstate-epp` moving P-state, a background task taking a core, the scheduler migrating the echo thread — lands in the gap rather than being averaged away inside a long iteration. The platform arm and the managed arm are exposed to that differently only by luck, which is exactly the size of the effect that was being reported as a stack difference.

A diagnostic at `66121686a` on linuxmini, on a fresh Release build, made the artefact visible. The evidence that stands is the warm `probe quic-cell`: managed 129.4 µs, platform 136.4 µs, **1.054×**. The managed p95 on that probe was 175 µs against the platform's 150 µs. Five runs of the then-current 2 ms job on that same fresh build spread from 0.801× to 1.056× with median 0.971×. The 0.804 in Step 5 is that short job.

**Withdrawn figure.** The commit message of `738854e0f` cites "1.134× under the default BenchmarkDotNet job" (121.8 µs managed against 138.2 µs platform) as motivation. That run started before the benchmark DLL on linuxmini was rebuilt. The DLL was dated 30 November 2026, and its output showed 1 operation per invocation where this tree runs 16. **That 1.134× is withdrawn. It is not evidence for this methodology change and it is not a measurement of this stack. Do not cite it.** The Windows steady-state ratio at `65b50ac43` is also 1.134, and it is a different number: the median of three `bulk-steady` launches (220.07 µs platform against 194.06 µs managed). A later reader who wants the 1.134 that is evidence wants that Windows row, or the 1.054× warm probe, and wants nothing from the withdrawn default-job line.

**What changed, and why it keeps the comparison fair.** A second config, `QuicBulkBenchmarkConfig`, is added next to `TlsBenchmarkConfig` in `benchmarks/Titanium.Managed.Benchmarks/BenchmarkConfig.cs`, and only `QuicBulkBenchmarks` is moved onto it. The job is `Job.Default.WithWarmupCount(3).WithIterationCount(10).WithLaunchCount(1).WithIterationTime(TimeInterval.FromMilliseconds(250)).WithId("bulk-steady")`. **`InvocationCount` is deliberately not set**, so BenchmarkDotNet's pilot chooses it — the pilot picked 608 to 1,952 invocations per iteration across the nine launches, and a per-arm count that differs slightly between arms is the pilot doing its job — and every iteration is therefore at least 250 ms in both arms. That removes the 2 ms warning for both arms equally, and both arms run the same job, same iteration count, same launch count and the same pilot, so the platform/managed ratio still compares like with like. The diagnoser, columns, exporter and logger are identical to `TlsBenchmarkConfig` (`MemoryDiagnoser.Default`, `StatisticColumn.Median`, `StatisticColumn.P95`, `JsonExporter.Full`, `ConsoleLogger.Default`). This is a methodology correction to a broken measurement, not a relaxation of the bar: the pass threshold stays **0.98** and the ratio convention stays **platform / managed, higher is better**.

`TlsBenchmarkConfig` itself is **unchanged** — 1 warm-up, 10 iterations, `InvocationCount=1`, `UnrollFactor=1`, `LaunchCount=1`. `QuicHandshakeBenchmarks`, `QuicSmallFlowBenchmarks` and every TLS cell stay on it. The official handshake, 100-byte and all TLS cells were **not** part of this fix, were **not** re-measured in this unit, and their Step 5 figures stand unaltered.

**The 2 ms warning is gone.** It appears zero times in all nine new logs (three per machine, `grep -c "minimum observed iteration"` returns 0 in every one). In its place every log prints `Job=bulk-steady  IterationCount=10  IterationTime=250ms  LaunchCount=1  WarmupCount=3`.

### Method

Three separate Release BenchmarkDotNet process launches per machine of `--filter "*QuicBulkBenchmarks*"`, both arms in every launch, and every reported figure is the **median of the three launch medians**. `TITANIUM_QUIC_PLATFORM_LISTENER=1` was set for every launch on all three machines. `TITANIUM_MANAGED_AESGCM`, `TITANIUM_UDP_OFFLOAD`, `TITANIUM_SOAK_SECONDS` and `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK` were unset, so each managed arm carries its shipped per-OS default. Nine launches in total, all exited 0.

- **Windows** (this PC): AMD Ryzen 5 7640HS, 6 cores and 12 logical processors, .NET 10.0.15 on SDK 10.0.404, `X64 RyuJIT AVX-512F+CD+BW+DQ+VL+VBMI`. Apphost `benchmarks\Titanium.Managed.Benchmarks\bin\Release\net10.0\Titanium.Managed.Benchmarks.exe`. Both inbound UDP allow rules of group `Titanium managed stack` were confirmed present and enabled before the first launch and were still present and enabled after the last. Host load before the three reported launches was 8.9%, 4.6% and 6.7% of total processor time, with the CPU reported at 4301, 3430 and 4301 MHz. The first two attempts at this triple are not reported and were discarded: the agent doing this work was polling the same box, one arm ran at 10% host load, and platform-arm launch medians drifted monotonically 231 → 290 → 332 µs while within-launch spread stayed at 0.18% to 0.68% stddev, which is a sustained clock state rather than noise. The reported triple is the third set, taken after a seven-minute idle cooldown, and its launch medians agree within 5% on both arms.
- **linuxmini**: AMD Ryzen 5 7640HS, 12 logical and 6 physical cores, Ubuntu 26.04.1 LTS, .NET 10.0.15 on SDK 10.0.404, `$HOME/.dotnet/dotnet` with `$HOME/.dotnet` on `PATH` and in `DOTNET_ROOT`. A **separate clean detached worktree** at `738854e0f` (`git worktree add --detach`); the shared checkout was never stashed, reset, checked out, or cleaned. **All 12 CPUs read `powersave`** before the builds, before each launch, and again after the last (`12 powersave`, `not_powersave=0` every time). One-minute load before the three launches was 0.42, 1.46 and 1.90, and after them 1.46, 1.90 and 3.08.
- **macmini**: Apple M1, 8 cores, macOS 26.6.2, arm64, native `~/.dotnet/dotnet` (Mach-O, SDK 10.0.404, runtime 10.0.15), never the Homebrew bash wrapper. **`DYLD_LIBRARY_PATH=/opt/homebrew/lib` on each measured launch only**, never in a profile, never in the product. Verified in that exact shape before any cell was trusted: `QuicListener.IsSupported=True`, `QuicConnection.IsSupported=True`, `MsQuicApi.Version=2.6.4.0`, `MsQuicApi.MsQuicLibraryVersion=libmsquic.dylib 2.6.4.0 (Unknown)`, `NotSupportedReason=<null>`, `UsesSChannelBackend=False`, and Homebrew `libmsquic 2.6.4`; the same binary without the variable printed `IsSupported=False` with `NotSupportedReason=Unable to load MsQuic library version '2'`. Also a separate clean detached worktree at `738854e0f`. The driver **waited for the 1-minute load to fall below 2.5** before each launch — the starting reading was 3.16, so no cell was taken at that point, because an earlier macmini run was invalidated at load 14 to 21. Load before the three launches was 2.05, 2.45 and 2.18, and after them 2.73, 2.60 and 3.02.

### Steady-state results, all three OSes

Latency in µs per 64 KiB transfer as BenchmarkDotNet printed it; allocation is MemoryDiagnoser bytes per operation on the benchmark thread. Median and p95 are each the **median of the three launch values**. Ratio is **platform / managed**, so higher is better. Pass is **≥ 0.98**.

| OS | Platform median | Managed median | **Ratio** | Pass at 0.98 | Platform mean | Managed mean | Platform p95 | Managed p95 | Allocated, platform | Allocated, managed | Alloc managed/platform |
| --- | ---: | ---: | ---: | :---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows | 220.07 µs | 194.06 µs | **1.134** | **pass** | 221.60 µs | 196.16 µs | 236.16 µs | 202.90 µs | 66.29 KB | 64.79 KB | 0.9775 |
| linuxmini | 138.54 µs | 119.83 µs | **1.156** | **pass** | 136.00 µs | 119.99 µs | 140.23 µs | 121.52 µs | 65.22 KB | 64.66 KB | 0.9914 |
| macmini | 382.94 µs | 326.34 µs | **1.173** | **pass** | 385.00 µs | 332.17 µs | 392.25 µs | 347.24 µs | 66.07 KB | 64.65 KB | 0.9785 |

Per-launch platform/managed ratios, so the median can be checked against its parts: Windows **1.134, 1.080, 1.100** (platform medians 220.07 / 208.32 / 220.49 µs, managed 194.06 / 192.94 / 200.49 µs); linuxmini **1.134, 1.125, 1.167** (platform 135.93 / 139.29 / 138.54 µs, managed 119.83 / 123.83 / 118.74 µs); macmini **1.180, 1.165, 1.173** (platform 382.12 / 391.34 / 382.94 µs, managed 323.81 / 335.81 / 326.34 µs). **Every one of the nine launches is above 0.98 on its own**, so no cell depends on the median-of-three to clear the bar.

Allocation parity holds on this cell on all three machines: managed is **below** platform everywhere, by 1.52 KB on Windows, 0.56 KB on linuxmini and 1.42 KB on macmini.

### The previous Step 5 numbers, preserved

These are the `InvocationCount=1` figures from the section above, at **`66121686a`** on **2026-12-03**, kept here unchanged and unedited so nothing is overwritten by the correction. Same ratio convention, same pass bar.

| OS | Platform median | Managed median | Ratio | Pass at 0.98 | Platform p95 | Managed p95 | Allocated, platform | Allocated, managed |
| --- | ---: | ---: | ---: | :---: | ---: | ---: | ---: | ---: |
| Windows | 306.1 µs | 310.9 µs | 0.985 | pass | 318.1 µs | 316.2 µs | 66.28 KB | 64.83 KB |
| linuxmini | 158.7 µs | 197.4 µs | **0.804** | **fail** | 201.7 µs | 245.2 µs | 66.37 KB | 66.09 KB |
| macmini | 458.9 µs | 443.8 µs | 1.034 | pass | 514.5 µs | 449.5 µs | 66.24 KB | 64.85 KB |

These are the numbers the 2 ms job produced. The linuxmini 0.804 that drove the Step 5 verdict is in the middle row, and it is the one this unit explains rather than disputes: on a job whose iterations are ≥ 250 ms, the same commit and the same arms give 1.156.

### Decision Gate

The Step 5 gate branches are unchanged: all three OSes at or above 0.98 with allocation parity → 06c **passes**; any cell in 0.90 to 0.98 → record it and a cheap follow-up is allowed, no redesign; any cell below 0.90 → record it and the work stops for the user's decision.

- Windows bulk **1.134**, linuxmini bulk **1.156**, macmini bulk **1.173**. All three clear 0.98, on the median and in every individual launch, with allocation parity on all three. **No bulk cell sits in the 0.90-to-0.98 band and none is below 0.90**, so neither the second nor the third branch fires on this cell.
- The macOS handshake was already closed at **1.089** in Step 5, above 0.98, and is untouched here.

**Verdict: the first branch fires — 06c passes on the bulk cell.** The 0.804 that stopped the work was the 2 ms job, not the stack; with iterations of at least 250 ms the managed bulk path is ahead on all three machines by 13.4% to 17.3%. Stated plainly, two caveats: (1) this unit re-measured **only** the bulk cell, so the handshake, 100-byte and TLS cells stand on their Step 5 figures and were not re-derived under the new job; (2) the handshake **allocation** shape is still managed-above-platform on all three machines, exactly as Step 5 recorded it, and a config-only change does not touch it — allocation parity holds on bulk and the 100-byte cell, and fails on the handshake cell, which remains the separate, previously recorded condition.

### Correction: the default-job 1.134× is withdrawn

Recorded with the steady-state result at `65b50ac43`. The sentence this section used to carry, and the commit message of `738854e0f`, treated a linuxmini BenchmarkDotNet default-job ratio of **1.134×** (121.8 µs managed against 138.2 µs platform) as evidence that the stack was already ahead. That figure came from a diagnostic whose benchmark DLL was still the 30 November build. The log showed 1 operation per invocation. This tree's bulk cell runs 16. **The figure is withdrawn.** Citing it as the reason the methodology changed, or as a property of the stack at `66121686a` or later, is a mistake.

The evidence that remains is two measurements, and only these:

1. The fresh-build warm probe at `66121686a`, `probe quic-cell`, gap 0: managed **129.4 µs**, platform **136.4 µs**, ratio **1.054×**. Managed p95 on that probe was 175 µs against platform 150 µs.
2. The steady-state job recorded at `65b50ac43`: Windows **1.134** (220.07 µs platform against 194.06 µs managed), linuxmini **1.156** (138.54 against 119.83), macmini **1.173** (382.94 against 326.34). The Windows 1.134 is this row. It is the median of three `bulk-steady` launches. It is a different measurement from the withdrawn default-job 1.134×, which was a linuxmini number from a stale DLL and which this paragraph exists to retire.

### Gapped-burst probe (tracked, non-gating)

The same fresh-build diagnostic on linuxmini at `66121686a` ran `probe quic-cell <arm> 5 1 0 20`: a 5 s window, 1 warmup operation, 0 ms of extra idle, and a **20 ms gap between transfers**. The gap is outside the timed transfer. The probe reports wall time and `ThreadPool` work items per transfer (`ThreadPool.CompletedWorkItemCount`). It is the bulk cell's 16 back-to-back 64 KiB transfers on one warm connection, with the threads allowed to go idle between operations, which is the shape the 2 ms BenchmarkDotNet iteration was sampling.

| linuxmini, `66121686a`, fresh Release build | Platform | Managed | Ratio (platform / managed) |
| --- | ---: | ---: | ---: |
| Warm `probe quic-cell` (gap 0) | 136.4 µs | 129.4 µs | 1.054 |
| Gapped `probe quic-cell` (20 ms gap) | 256.8 µs | 290.4 µs | **0.884** |
| ThreadPool work items per transfer | 10.4 | 29.4 | |

The gap raises the platform transfer from 136.4 µs to 256.8 µs and the managed transfer from 129.4 µs to 290.4 µs. The managed arm queues about three times the pool items (29.4 against 10.4) and, on the same windows, about 839.8 µs of CPU across its threads against the platform's 456.7 µs. That is why a job built from 2 ms bursts, with the machine idle between them, read 0.804 while the warm probe read 1.054.

**Label: tracked, non-gating.** The gapped probe explains the old 2 ms artefact. It is a burst metric. It is not a parity cell, it does not use the 0.98 bar, and a later change is not kept or reverted on it. The parity cells remain the steady-state bulk job and the Step 5 handshake and 100-byte cells.

### Handshake allocation, unchanged by the methodology fix

The methodology commit changes only the bulk job. It does not change handshake allocation. The Step 5 shape stands, on all three operating systems, with managed above platform:

| Handshake allocation | Platform | Managed | Managed above platform |
| --- | ---: | ---: | ---: |
| Windows | 105.74 KB | 171.67 KB | 65.9 KB |
| linuxmini | 108.18 KB | 166.16 KB | 58.0 KB |
| macmini | 117.01 KB | 210.69 KB | 93.7 KB |

Bulk and the 100-byte cell stay at allocation parity (managed below platform). The handshake cell does not. That was true before `738854e0f` and it is true after it.

### QUIC key update (RFC 9001 section 6)

Key update is wire-visible protocol behaviour required by RFC 9001 sections 6.1 to 6.3, with the section 6.5 packet-number rule and the section 6.6 AEAD confidentiality limit. It is not a datapath optimisation. A 1-RTT packet whose Key Phase matches the current keys still opens with one `OpenFrom` on the current protector; the next keys are derived ahead of time and used only when that open fails. Header protection is not updated. The change does not alter transport parameters, connection-ID length, or Initial sizing, and it does not touch the benchmark job. It ships on every connection because a peer can initiate it. The AES-GCM confidentiality limit is 2^23 packets per key. When a further update is not possible, the connection closes with `AEAD_LIMIT_REACHED` (0x0f). The handshake, 100-byte, and bulk cells are unchanged by this record: the steady-state ratios above stand, and this unit did not re-run BenchmarkDotNet.

### ML-KEM-768 fallback, handshake with the group not negotiated

ML-KEM-768 (FIPS 203, k = 3) is the managed fallback for X25519MLKEM768 when platform `MLKem` is absent. It reuses the existing X25519 ladder. The default ClientHello is unchanged: supported groups are `0x001D` and `0x0017`, and the only key share is X25519. A connection that does not enable the hybrid, including every handshake with no fingerprint profile, never offers the group and never runs ML-KEM. A Chrome profile at full fidelity still offers it, because that profile already did. `FipsApprovedOnly` still drops the group. Datapath, fingerprint-neutral.

Known answers are the NIST ACVP-Server ML-KEM-768 internalProjection at `975de31`: 25 key generations, 25 encapsulations, 5 honest decapsulations, and 5 modified ciphertexts. The modified cases match the published implicit-rejection secret. A separate tamper check computes `J(z || c)` with SHAKE256 and requires that value. Two managed peers agree on the hybrid shared secret. SHA-3 and SHAKE short vectors from FIPS 202 match, including a SHAKE128 squeeze past one rate block.

linuxmini, governor `powersave`, Release, `probe handshake-loop managed memory` for 5 seconds, three runs, ML-KEM not negotiated. Before, at `8b875bc13`: 887.9, 906.0, and 917.7 µs, median **906.0 µs**. After this change: 907.5, 909.5, and 911.9 µs, median **909.5 µs** (+3.5 µs, inside the before spread). Client-thread bytes per handshake stayed 152.6 KB. The non-hybrid handshake did not regress. `TlsBenchmarkConfig` was not touched.

### 0-RTT early data, off unless both peers and the caller ask

TLS 1.3 0-RTT and QUIC 0-RTT are opt-in. A connection that does not set `EnableEarlyData`, and a peer that does not accept it, sends the same ClientHello and the same QUIC transport parameters as before. The `early_data` extension is written only when the caller asked, a ticket advertised `max_early_data_size`, and no fingerprint profile is set. A fingerprint profile turns the offer off. The server writes `max_early_data_size` (16,384) into a NewSessionTicket only when it was given an `EarlyDataAntiReplay` and no fingerprint profile; a ticket with no early-data limit is the same bytes as before. QUIC does not send `EndOfEarlyData` (RFC 9001 section 8.3). A 0-RTT packet carries no ACK frame. Its long-header type is `0xD0`; Initial stays `0xC0` and Handshake stays `0xE0`, and that byte is used only when a 0-RTT packet is actually sent.

**Replay.** `EarlyDataAntiReplay` remembers a SHA-256 of the ticket ciphertext and admits it once. An entry lives until the caller-supplied expiry, which this stack sets to the ticket's issue time plus its lifetime (6 hours). The register holds 4,096 tickets. A full register or a second presentation rejects 0-RTT and the handshake continues at 1-RTT; the early bytes are sent once after the handshake. The register is process-local: a restart forgets it, so one replay of an unexpired ticket can succeed after a restart. It does not bind the application bytes, so a new ticket can carry the same request.

**Forward secrecy.** 0-RTT is encrypted under the resumption PSK and is not forward secret. `TlsStream` and `ManagedQuicConnection` expose `EarlyDataAccepted` and `EarlyDataLacksForwardSecrecy`. The second is true when early bytes were written or accepted, including a client send that the server later rejected.

**Rejection.** A peer that does not accept early data does not fail the handshake. The client sends the bytes once, after the handshake, as ordinary application data. If the peer accepts them, the client does not send that prefix again. More early data than the ticket allows is `unexpected_message` (10). A HelloRetryRequest drops the offer: the second ClientHello has no `early_data` extension, and the bytes go out at 1-RTT.

**Limits that are not the happy path.** QUIC 0-RTT has its own packet-number space in the loss detector, and that space is empty on a connection that never sends 0-RTT, so acknowledgement timing for Initial, Handshake, and 1-RTT is unchanged. A lost 0-RTT packet is not rebuilt as a 0-RTT retransmission; a rejected flight is resent at 1-RTT. 0-RTT packets are delivered and not acknowledged. The internal handshake output cap is 32,768 bytes so a ClientHello plus 16 KiB of early records fits in one flight. Ordinary flights still start at 256 bytes and stay under 16 KiB. That cap is not on the wire. RFC 8470 is a public policy (`TlsEarlyData`: safe methods GET, HEAD, OPTIONS, and TRACE, the `Early-Data: 1` header, and status 425). The proxy does not attach an HTTP request to 0-RTT, because authentication finishes before the request is written.

**Tests.** `EarlyDataTests` on TLS covers accept, clean fallback, a replayed ticket (second accept, third reject, bytes still delivered at 1-RTT), a hello that does not offer `early_data` when the caller did not ask, overflow alert 10, and HelloRetryRequest. The QUIC tests cover the same accept, fallback, replay, and not-offered cases, plus a fingerprint profile that suppresses the offer. Windows Release, excluding Slow and Perf: TLS 263 passed and 2 skipped (the two macOS key tests), QUIC 261 passed with `TITANIUM_UDP_OFFLOAD` unset and again with it set to 0.

**Resumed handshake with 0-RTT not used.** `probe resume`, in-memory, 50 warm-up handshakes and 300 measured, Release, this PC, the pre-change tree and this tree alternated. Pre-change: 565.5, 549.3, and 570.7 µs, median **565.5 µs**. After: 555.8, 592.8, and 563.4 µs, median **563.4 µs**. The resumed path did not regress. An earlier isolated reading of 497.1 µs was a faster clock state; the pre-change tree in this session read 549 to 571 µs. `TlsBenchmarkConfig` was not touched.

## Phase 0b Step 1: QUIC CPU attribution

Measurement only. No product code changed, no `TlsBenchmarkConfig`, `QuicBenchmarks.cs`, `WarmupCount`, `InvocationCount`, `IterationCount` or `OperationsPerInvoke` changed, no Tier 2 BenchmarkDotNet run, no soak, and no 10k handshake sample. linuxmini only. macmini was not measured.

**Method.** linuxmini (hostname `LinuxMini`, Ubuntu 26.04.1 LTS, 12 logical processors, .NET SDK 10.0.404). Release apphost of `Titanium.Managed.Benchmarks` in a detached worktree at `~/work/p0b-cpu-attr` pinned to `55a4f1287`, never in the shared `~/work/twp`. The shared checkout was not stashed, reset, checked out, or cleaned. `$HOME/.dotnet/dotnet` with `$HOME/.dotnet` on `PATH` and in `DOTNET_ROOT`. `TITANIUM_MANAGED_AESGCM` and `TITANIUM_UDP_OFFLOAD` unset, so the managed arm is the shipped Linux default (managed AES-GCM, not libcrypto). `TITANIUM_QUIC_PLATFORM_LISTENER=1` on the platform arm only, libmsquic 2.6.4 from `/usr/lib/x86_64-linux-gnu`. Both peers in one process, loopback ephemeral ports.

The profiled command is `probe quic-cell <arm> 8 20 2500 0`: the fixed bulk cell, 16 back-to-back 64 KiB transfers on one warm connection, 8 s measured, 20 warm-up operations, a 2.5 s pause so `perf` attaches at `measure-start`, gap 0. The pause is outside the probe's CPU window. `sudo -n perf record -F 997 -e cycles -g -k 1 -p <pid>` for 7 s of that window, with `DOTNET_PerfMapEnabled=1` and `DOTNET_EnableWriteXorExecute=0` in the profiled process. Plain `sudo -n perf`. `-k 1` is the E2 requirement so managed frames in the perf map are sampled as call chains rather than raw addresses. Samples whose stack contains `sched_yield` or `LowLevelLifoSemaphore.Wait` are removed, and nothing else is. Microseconds are kept-or-excluded sample count times (the probe's own all-thread CPU per transfer, user plus kernel, divided by samples captured), so the excluded spin keeps its share of the total and the kept frames are not inflated. Governor `powersave` on all 12 CPUs before every window and never written. `perf_event_paranoid` was -1 before every window and never written. One-minute load before the managed window was **0.20** (after it, 1.00) and before the platform window **0.47** (after it, 1.09). No `RpsLoadProbe`, `dotnet-trace`, `dotnet-dump`, `dotnet-gcdump`, `twp-yarp`, or `BenchmarkDotNet` process was running before either window.

**Samples, and the idle-spin headline.** Managed captured **38,970** samples and removed **16,503 (42.35%)**, leaving **22,467**. Platform captured **28,781** and removed **10,866 (37.75%)**, leaving **17,915**. That excluded share is the idle spinning: **336.0 µs** of the managed transfer and **188.4 µs** of the platform transfer. Active CPU is what remains: **457.4 µs** managed and **310.5 µs** platform.

**Side by side, microseconds per transfer, with and without the idle spin.** Wall is the probe's timed transfer. Cores are that column's CPU divided by wall.

| | Managed, all CPU | Managed, idle spin removed | Platform, all CPU | Platform, idle spin removed |
| --- | ---: | ---: | ---: | ---: |
| CPU, µs/transfer | **793.4** | **457.4** | **498.9** | **310.5** |
| of which user / kernel | 450.2 / 343.3 | | 264.4 / 234.4 | |
| Wall, µs/transfer | 139.5 | 139.5 | 119.8 | 119.8 |
| Cores busy (CPU / wall) | **5.69** | **3.28** | **4.16** | **2.59** |
| Managed / platform | **1.59×** | **1.47×** | | |

The cited 840 against 457 µs (1.84×, about 6.2 against 3.3 cores) is not this window. This window is **793.4 against 498.9 µs, 1.59×**, and **5.69 against 4.16 cores** before the exclusion, **457.4 against 310.5 µs, 1.47×**, and **3.28 against 2.59 cores** after it. The active gap is **147 µs**. Of the 294.5 µs total gap, the excluded spin is 147.6 µs and the active remainder is 146.9 µs. Half, not most.

**Component split of the active samples.** Share is of samples kept after the exclusion. Microseconds are the E2 scaling above, so they sum to the active column, not to 100% of a rebased total. `libcoreclr.so` on this machine has no symbols, so a leaf the runtime did not name stays `[unknown]` and GC cannot be separated from the rest of that library. `libclrjit` is the JIT compiler and is named on its own. Managed libcrypto is **0**: the packet AEAD is `QuicManagedAesGcm`, and no sample on the managed arm has `libcrypto` anywhere in the stack.

| Active CPU | Managed share | Managed µs | Platform share | Platform µs |
| --- | ---: | ---: | ---: | ---: |
| kernel | 34.14% | 156.2 | 42.18% | 131.0 |
| `libcoreclr` (unnamed; GC not separable) | 30.52% | 139.6 | 16.43% | 51.0 |
| Titanium managed leaves | 21.73% | 99.4 | 0.28% | 0.9 |
| other managed JIT (CoreLib and friends) | 6.74% | 30.8 | 3.20% | 9.9 |
| libc / native | 3.41% | 15.6 | 14.86% | 46.2 |
| `libmsquic` | | | 8.57% | 26.6 |
| `libcrypto` | 0 | 0 | 8.52% | 26.5 |
| `libclrjit` | 0.55% | 2.5 | 0.50% | 1.6 |
| other | 2.92% | 13.3 | 5.44% | 16.9 |

Platform libc is mostly `__memset_avx512_unaligned_erms` (25.4 µs, 8.18% of active) and `__memmove_avx512_unaligned_erms` (13.2 µs, 4.25%). Platform `libcrypto.so.3` is stripped, so the 26.5 µs is the whole library. Perf's own leaves (`perf_ctx_unlock` and the PMU hooks) are 2.0% of managed active samples (9.3 µs) and 3.3% of platform (10.3 µs). They stay in the denominator. The mandated exclusion does not remove them.

**One population the exclusion does not catch, same caveat as E2.** Of the kept `libcoreclr` `[unknown]` leaves, **4,819 managed samples (98.1 µs, 21.45% of active)** and **2,527 platform samples (43.8 µs, 14.11% of active)** are a depth-11 unnamed runtime stack with `start_thread` at the root and **no Titanium frame and no thread-pool frame**. That is the worker-loop spin E2 described, still inside "active" because the frames are not named `sched_yield` or `LowLevelLifoSemaphore.Wait`. It is not protocol time. The rest of the unnamed `libcoreclr` leaves sit under a Titanium frame (managed 38.7 µs, platform 2.6 µs) or a thread-pool frame (2.5 µs and 4.5 µs) and stay with the work that called them. Subtracting only the no-managed-frame stack leaves **359.3 µs managed against 266.7 µs platform, 1.35×, a 93 µs gap**.

**Top Titanium managed leaves, managed arm** (share of the 22,467 kept samples; µs per transfer):

| # | share | n | µs | frame |
| ---: | ---: | ---: | ---: | --- |
| 1 | 7.08% | 1591 | 32.4 | `QuicManagedAesGcm::Bulk` |
| 2 | 1.40% | 315 | 6.4 | `QuicPacketProtector::Decrypt` |
| 3 | 1.11% | 249 | 5.1 | `QuicManagedAesGcm::Crypt` |
| 4 | 0.93% | 209 | 4.3 | `QuicConnectionSession::FlushAsync` |
| 5 | 0.43% | 97 | 2.0 | `QuicConnectionCore::IndexOf` |
| 6 | 0.42% | 94 | 1.9 | `ManagedQuicListener::AcceptDatagramAsync` |
| 7 | 0.39% | 87 | 1.8 | `QuicFrameReader::TryNext` |
| 8 | 0.36% | 80 | 1.6 | `QuicPacketProtector::OpenFrom` |
| 9 | 0.33% | 75 | 1.5 | `QuicHeaderProtection::Apply` |
| 10 | 0.30% | 68 | 1.4 | `QuicConnectionCore::TryStageSealed` |
| 11 | 0.30% | 68 | 1.4 | `QuicPacketProtector::Seal` |
| 12 | 0.30% | 67 | 1.4 | `QuicLossRecovery::ReleasePayload` |

The next CoreLib leaves are `SpanHelpers::Memmove` at 3.9 µs (0.86%) and `ThreadPoolWorkQueue::Dispatch` at 3.3 µs (0.73%). The order matches E2: `Bulk`, then `Decrypt`, then `Crypt`, and no later frame above 5 µs. `Bulk` at 32.4 µs is real cipher work. It is 32 µs of the 147 µs active gap, not the gap.

**Per-thread CPU, as `probe quic-cell` printed it on the profiled windows** (µs per transfer, the ten busiest threads still alive). These counters include each thread's yield and wait time, so a busy line is "this thread ran", not "this thread ran protocol code".

Managed, nine threads sit in a band and a tenth drops: **81.5, 80.9, 79.7, 76.8, 76.2, 76.2, 75.2, 73.6, 71.3, 47.6**. Platform falls off after six: **112.6, 79.8, 72.9, 64.0, 61.4, 58.0, 17.8, 8.1, 5.7, 3.6**. About nine managed threads are actually executing per transfer, against about six on the platform arm. The managed arm is not one hot thread plus a crowd of threads that are merely awake.

**Gapped burst, the number the plan cites.** Separate from the profile. `probe quic-cell <arm> 5 1 0 20` (5 s, 1 warm-up operation, no pause, 20 ms gap outside the timed transfer). Load before the managed window **0.26**, before the platform window **0.24**. Both arms `powersave`, paranoid -1, no competing probe.

| linuxmini, `55a4f1287` | Platform | Managed |
| --- | ---: | ---: |
| Wall, µs/transfer | 278.4 | 285.7 |
| CPU, all threads, µs/transfer | **924.3** | **1523.7** |
| Thread-pool items per transfer | **10.7** | **29.6** |
| Cited at `66121686a` | 10.4 items, 456.7 µs | 29.4 items, 839.8 µs |

**The thread-pool counts are reproduced: 29.6 against 10.7, where the plan says 29.4 against 10.4.** The CPU totals are not. Both arms are higher than the citation, and the ratio is **1.65×** (1524 / 924) rather than 1.84×. The same probe's steady window, above, already queued 28.0 managed items against 13.3 platform, so the item count is a property of the transfer. The gapped CPU is higher because the probe's CPU counter includes the untimed 20 ms gap and the wall does not. Dividing that CPU by the timed wall prints 533% and 332% (5.33 and 3.32 cores). The platform 3.3 matches the citation's core figure; the absolute microseconds do not. Per-thread on this burst, managed's ten busiest are all still high (**161.7, 149.3, 146.1, 146.1, 139.9, 136.8, 133.7, 130.6, 115.0, 99.5**) and platform's drop after four heavy threads (**263.0, 176.4, 170.2, 145.4**, then 55.7, 43.3, 21.7, 18.6, 9.3, 3.1).

A perf pass over that same gapped command was taken and is not the attribution above. It removed 37.11% of managed samples (1,669 of 4,497) and 35.45% of platform samples (1,222 of 3,447), the same band as the steady cell, but the window is mostly idle, so perf's own PMU sched-in hooks are a large share of the few samples and `libclrjit` is 9.6% of managed active with only one warm-up operation. Those component microseconds are not used.

**Verdict.** The idle spin does **not** account for most of the gap, and it should not change what Step 3 does. On the profiled cell the managed arm spends 1.59× the platform's CPU (793.4 against 498.9 µs). Removing `sched_yield` and `LowLevelLifoSemaphore.Wait` — 42.35% of managed samples and 37.75% of platform samples — leaves 457.4 against 310.5 µs, still **1.47×**, a **147 µs** gap. That exclusion is half the microsecond gap and no more. The cycles that remain are real work: 99 µs of Titanium leaves, led by `QuicManagedAesGcm::Bulk` at 32 µs, against 27 µs of `libmsquic` and 27 µs of `libcrypto` on the platform arm, and 156 µs of kernel against 131 µs. The unnamed worker-loop stack E2 already separated is a further 98 µs against 44 µs inside the active set; taking it out as well still leaves 359 against 267 µs, **1.35×**. Even on that wider reading, spinning is the larger part of the original 294 µs difference and a real gap of about 93 µs is still there. The thread-pool fan-out is also real and is not the same fact as the spin: the gapped burst queues **29.6 items against 10.7**, and the steady cell has about nine managed threads in a 71–82 µs band against about six platform threads. Step 3 still has a CPU gap to isolate. It is not an artefact of idle threads.

## Managed HTTP/3 verification: Linux and macOS

**Measurement and recording only.** The managed HTTP/3 wiring that landed in `494a6852d`, `0729343d2` and `fee6f7b8b` was already proven on Windows: `Titanium.Quic.Tests` 263 of 263, and the `Http3*` integration classes 191 of 191, both with `TITANIUM_UDP_OFFLOAD` unset and again with it set to `0`. This unit runs the same suites on linuxmini and macmini at `fee6f7b8b`, in Release, one `dotnet test` process at a time per host. No product source, no test, and no benchmark configuration was changed. No soak ran and the 10k handshake sample did not run; every socket is a loopback ephemeral port.

**Verdict: the two machines do not reproduce Windows, and the difference is one test.** `Titanium.Quic.Tests` is at **263 of 263** on both hosts in both offload states. The whole-`Http3` integration set is clean on macmini with the offload unset, and linuxmini is clean in neither state; **`ManagedHttp3ProxyTests.LargeBody_256KiB_RoundTrips` fails intermittently on both linuxmini and macmini**, and it is the only test that failed anywhere in this unit. It is not the recorded port-contention shape (no `SocketException`, no `EADDRINUSE`) and it is not host load: in-class failures appear at one-minute loads of 0.27 and 0.75 on linuxmini and 1.00 to 1.71 on macmini, while eight consecutive isolated runs passed on each host at loads up to 5.31 on linuxmini and 4.46 on macmini. The signature is always the same, a `System.Net.Quic.QuicException: The connection timed out from inactivity` raised from `QuicStream.ReadAsync` inside `Http3Frame.ReadAsync`, i.e. the client waited the full 30 s client `IdleTimeout` for a response frame that never arrived.

### Per-OS, per-offload counts

`Titanium.Quic.Tests`, `--filter "TestCategory!=Slow&TestCategory!=Perf"`.

| OS | `TITANIUM_UDP_OFFLOAD` | Pass / total | Load1 before | Duration |
| --- | --- | ---: | ---: | ---: |
| linuxmini | unset | **263 / 263** | 1.30 | 9 s |
| linuxmini | `0` | **263 / 263** | 1.21 | 9 s |
| macmini | unset | **263 / 263** | 1.48 | 20 s |
| macmini | `0` | **263 / 263** | 1.53 | 21 s |

`Titanium.Web.Proxy.IntegrationTests`, `--filter "FullyQualifiedName~Http3"` (all 191 `Http3*` tests, including `Http3UdpBlackholeRegressionTests`).

| OS | `TITANIUM_UDP_OFFLOAD` | Pass / total | Failed | Load1 before | Duration |
| --- | --- | ---: | --- | ---: | ---: |
| linuxmini | unset | **190 / 191** | `LargeBody_256KiB_RoundTrips` | 1.12 | 1 m 41 s |
| linuxmini | `0` | **190 / 191** | `LargeBody_256KiB_RoundTrips` | 1.12 | 1 m 39 s |
| macmini | unset | **191 / 191** | — | 1.75 | 2 m 5 s |
| macmini | `0` | **190 / 191** | `LargeBody_256KiB_RoundTrips` | 1.50 | 2 m 24 s |

`Titanium.Web.Proxy.IntegrationTests`, `--filter "FullyQualifiedName~ManagedHttp3ProxyTests"` (the six managed-stack tests). Because a single run of six is a weak sample once a test is intermittent, this table gives every run taken, not one.

| OS | `TITANIUM_UDP_OFFLOAD` | Runs | Result of each run | Load1 before each |
| --- | --- | ---: | --- | --- |
| linuxmini | unset | 4 | 6/6, 6/6, 6/6, 6/6 | 0.92, 0.76, 1.31, 1.59 |
| linuxmini | `0` | 3 | 5/6, 5/6, 5/6 | 0.75, 0.27, 0.69 |
| macmini | unset | 5 | 5/6, 5/6, 5/6, 5/6, 5/6 | 1.33, 1.59, 1.21, 1.00, 1.21 |
| macmini | `0` | 2 | 5/6, 5/6 | 1.18, 1.71 |

`Titanium.Web.Proxy.IntegrationTests`, `--filter "FullyQualifiedName~Http3UdpBlackholeRegressionTests"` (the UDP blackhole class on its own, six tests).

| OS | `TITANIUM_UDP_OFFLOAD` | Pass / total | Load1 before | Duration |
| --- | --- | ---: | ---: | ---: |
| linuxmini | unset | **6 / 6** | 0.63 | 26 s |
| linuxmini | `0` | **6 / 6** | 0.81 | 26 s |
| macmini | unset | **6 / 6** | 1.93 | 21 s |
| macmini | `0` | **6 / 6** | 1.40 | 24 s |

Suites run, stated plainly: `Titanium.Quic.Tests` with the Slow and Perf categories excluded, the six-test `ManagedHttp3ProxyTests` class, the six-test `Http3UdpBlackholeRegressionTests` class, and one whole-`Http3` run per host per offload state that covers all 191 `Http3*` tests. The whole set is cheap enough to be worth running — about two minutes each — and it is the clearest evidence that `LargeBody` is intermittent rather than broken by construction: on macmini with the offload unset the whole-`Http3` run passed **191 of 191, `LargeBody` included**, after the six-test class had already failed twice in that same state.

### The one failing test, and the re-runs

Isolated re-runs of `ManagedHttp3ProxyTests.LargeBody_256KiB_RoundTrips`, one process per run, `--filter "FullyQualifiedName~ManagedHttp3ProxyTests.LargeBody_256KiB_RoundTrips"`.

| Host | State | Isolated result | Load1 | Then repeated, isolated | Tally |
| --- | --- | --- | ---: | --- | --- |
| macmini | unset | **1 / 1 pass** (1 s) | 1.45 | 8 runs | **8 / 8 pass**, loads 4.46 down to 3.63 |
| macmini | `0` | **1 / 1 pass** (1 s) | 1.15 | — | — |
| linuxmini | `0` | **1 / 1 pass** (1 s) | 1.26 | 3 runs | **2 pass, 1 fail**, loads 0.59, 0.81, 1.08 |
| linuxmini | unset | — | — | 8 runs | **8 / 8 pass**, loads 0.56 to 5.31 |

So both results are on the record for the test that needed isolating: **in-class it fails (5 of 6, on five separate runs on macmini and three on linuxmini in the `0` state), and isolated it passes 1 of 1 and then 8 of 8 on both hosts** — with one isolated failure on linuxmini in a three-run sequence, which is the evidence that the intermittent is not purely a within-class ordering effect.

A bisect on macmini narrowed the in-class dependency. Each line is a separate process, offload unset, filter naming only the tests listed.

| Subset | Result |
| --- | --- |
| `Http3ToHttp3_GetRoundTrip` + `LargeBody` | `LargeBody` **fails** at 30 s |
| `Inbound_ClientHttp3_SyntheticResponse_DoesNotOpenOrigin` + `LargeBody` | `LargeBody` **fails** at 30 s |
| `Outbound_Http11Client_ToManagedHttp3Origin` + `LargeBody` | `LargeBody` **fails** at 30 s |
| `GetRoundTrip` + `Inbound` + `Outbound` + `LargeBody` | **4 / 4 pass** (4 s) |
| `LargeBody` alone | **1 / 1 pass** (2 s) |
| `Streaming_RespondStreaming` + `LargeBody` | **2 / 2 pass** (2 s) |

`LargeBody` fails when it follows any single one of the three short tests and passes when it follows three of them or one `Streaming` test. That is a scheduling-sensitive failure, not a fixed order, and it means the class cannot be made reliable by reordering. Nothing was changed to try: this unit is measurement only.

### Host state

linuxmini stayed on the `powersave` governor for every run, with `perf_event_paranoid` at `-1`, and `TITANIUM_UDP_OFFLOAD` explicitly unset or `0` per run. macmini used the native `~/.dotnet/dotnet` (SDK 10.0.404) with `DYLD_LIBRARY_PATH=/opt/homebrew/lib` set per launch only, and `libmsquic 2.6.4` present at `/opt/homebrew/lib`; linuxmini had `libmsquic.so.2` at `/usr/lib/x86_64-linux-gnu`. Before every run each host was checked for `RpsLoadProbe`, `dotnet-trace`, `dotnet-dump`, `dotnet-gcdump`, `twp-yarp` and `BenchmarkDotNet`, and `uptime` was recorded. **Any launch whose one-minute load was above 2.0 was refused and retried rather than measured** — that gate fired seven times on macmini across this unit (loads 3.05, 2.73, 2.51, 2.30, 6.26, 5.84 and one busy check) and those attempts produced no result and are not counted above. The load1 column in the tables is the reading taken immediately before the accepted run. The non-`RpsLoadProbe` load on macmini during this window was Spotlight (`mds_stores` at 290% CPU) and `mediaanalysisd`, and on linuxmini the unrelated `Titanium.Inspector.Tests` builds in the shared checkout; those were waited out, not worked around.

### What is left open

`LargeBody_256KiB_RoundTrips` is **not verified on linuxmini or on macmini**, and managed HTTP/3 is therefore **not verified on all three operating systems**. The other 190 `Http3*` tests and all 263 `Titanium.Quic.Tests` tests are. The failure is a 30 s stall on a 256 KiB request body against a managed-stack origin, it reproduces on both hosts, and it does not reproduce on Windows in 191 of 191. It is recorded here as an open defect for the 9.0.0 release decision; nothing in this unit attempted a fix, and the Windows figures still stand as previously recorded.

## LargeBody stall: the probe retransmitted the old packet

**The counters chose flow-control credit, not a client that drops packets.** One in-class run of `ManagedHttp3ProxyTests` on linuxmini, `powersave`, load 0.71, `TITANIUM_UDP_OFFLOAD=0`, with a temporary probe that was removed before the commit. The server connection facing the test client, at the twelfth probe timeout:

`role=server sentDatagrams=151 receivedDatagrams=196 bytesInFlight=55330 inFlightPkts=47 cwnd=13319 ptoProbes=12 lastAcked=52 lastSent=100 decryptFailures=0 droppedPackets=0 declaredLost=0 peerMaxData=16777217 dataSent=65544 localMaxData=1048576 dataRecv=262194`

`stream id=0 streamOffset=0 credited=65536 pending=196694 ready=65536 peerMaxStreamData=65536 recvEnd=262187 bytesDelivered=262187 recvLimit=1048576`

The request had already been delivered (`bytesDelivered=262187`). The response, 65536 + 196694 = 262230 bytes, was queued. `streamOffset` (bytes framed) stayed 0. 65536 bytes had stream credit and were ready, and the congestion window refused them: `bytesInFlight` 55330 against `cwnd` 13319, so the sender rewound the frame. `peerMaxStreamData` stayed at the client's initial 65536, equal to `credited`, so the other 196694 bytes could not be credited. The client never received stream bytes, so it never sent `MAX_STREAM_DATA`. `declaredLost=0` with `lastAcked=52` and `lastSent=100`: the 47 in-flight packets are newer than the largest acknowledgement, and loss detection does not declare those lost. Each probe timeout retransmitted the oldest of those packets, which is not the response, and added still more bytes in flight. A passing run of the same stream reached `peerMaxStreamData=783043` and `streamOffset=262230`, so the window does grow once bytes are actually sent. The origin leg was finished and idle (`bytesInFlight=0`, `ptoProbes=0`).

That is the opposite of a client dropping the server's packets. `decryptFailures=0`, `droppedPackets=0`, no listener drops, and `receivedDatagrams` 196 is ahead of `sentDatagrams` 151: the test client was still sending and the server was still opening those datagrams.

**Server stack at that stall.** `dotnet-stack` showed no thread inside Titanium or HTTP/3. Every managed thread was idle in the pool, the timer, or the socket event loop. `WriteAsync` had already queued the response and returned; the bytes sat in the send buffer (`ready=65536`, `pending=196694`) while the timeout loop probed old packets. The client stack was the one already known: `QuicStream.ReadAsync` parked in `Http3VarInt.ReadExactSlowAsync`.

**Root cause.** A probe timeout retransmits the oldest unacknowledged payload and does not frame stream bytes the congestion window is refusing. Those packets are newer than the largest acknowledgement, so they are never declared lost, bytes in flight stay above the window, the 64 KiB of stream credit is never sent, and the peer never raises `MAX_STREAM_DATA`.

**Fix, and it is the real one.** On a probe timeout, when new stream data is ready and the congestion window would refuse it, the sender seals one packet of that data as the probe (RFC 9002 section 6.2.4; a probe may exceed the window). The old payload is not also sent. When the peer acknowledges the probe, the largest acknowledgement moves past the stuck packets, loss recovery frees them, and the normal send path continues. No idle timeout change, no keepalive, no window-size change, no ACK-frequency change. The wake timer was already ruled out and was not touched.

**Regression test.** `QuicSimulatorTests.AProbeTimeoutSendsStreamDataTheCongestionWindowIsRefusing` builds that order: a filler flight newer than the largest acknowledgement is probed until bytes in flight exceed the congestion window, then 64 new stream bytes are queued and one probe timeout is fired. Before the fix the probe is the filler and the new stream is not delivered. After the fix the peer receives those 64 bytes.

### Three-OS gate after the fix

`ManagedHttp3ProxyTests` five times in a row, in-class, `TITANIUM_UDP_OFFLOAD=0` (the state that failed on the instrumented run). Then `Titanium.Quic.Tests` (`TestCategory!=Slow&TestCategory!=Perf`) and the `Http3*` integration filter, each with the offload unset and again set to `0`. Loopback ephemeral ports only. linuxmini stayed on `powersave` with `perf_event_paranoid` at `-1`, in worktree `/home/jehonathant/work/twp-lb256`. macmini used `DYLD_LIBRARY_PATH=/opt/homebrew/lib` for the test process only, in worktree `/Users/jehonathant/work/twp-lb256`. Windows set `TITANIUM_ALLOW_WILDCARD_BIND_TESTS=1`, which is what lets the suite listen when MsQuic reports a loopback bind as wildcard.

`ManagedHttp3ProxyTests`, five consecutive in-class runs, `TITANIUM_UDP_OFFLOAD=0`. Every run was 6 of 6, `LargeBody_256KiB_RoundTrips` included.

| OS | Runs | Each run | Load1 before each |
| --- | ---: | --- | --- |
| Windows | 5 | 6/6, 6/6, 6/6, 6/6, 6/6 (46 s, 38 s, 38 s, 43 s, 45 s) | local |
| linuxmini | 5 | 6/6, 6/6, 6/6, 6/6, 6/6 (32 s, 32 s, 31 s, 32 s, 32 s) | 1.76, 1.14, 0.72, 0.66, 0.47 |
| macmini | 5 | 6/6, 6/6, 6/6, 6/6, 6/6 (36 s, 35 s, 36 s, 35 s, 35 s) | 1.95, 1.96, 1.82, 1.44, 1.29 |

`Titanium.Quic.Tests`, `TestCategory!=Slow&TestCategory!=Perf`. The new regression test is included, so the total is 264.

| OS | `TITANIUM_UDP_OFFLOAD` | Pass / total | Load1 before | Duration |
| --- | --- | ---: | ---: | ---: |
| Windows | unset | **264 / 264** | local | 10 s |
| Windows | `0` | **264 / 264** | local | 36 s |
| linuxmini | unset | **264 / 264** | 0.57 | 10 s |
| linuxmini | `0` | **264 / 264** | 0.64 | 1 m 9 s |
| macmini | unset | **264 / 264** | 1.52 | 20 s |
| macmini | `0` | **264 / 264** | 1.32 | 20 s |

`Titanium.Web.Proxy.IntegrationTests`, `FullyQualifiedName~Http3`, 191 tests.

| OS | `TITANIUM_UDP_OFFLOAD` | Pass / total | Load1 before | Duration |
| --- | --- | ---: | ---: | ---: |
| Windows | unset | **191 / 191** | local | 2 m 42 s |
| Windows | `0` | **191 / 191** | local | 2 m 40 s |
| linuxmini | unset | **191 / 191** | 0.81 | 1 m 13 s |
| linuxmini | `0` | **191 / 191** | 1.28 | 1 m 8 s |
| macmini | unset | **191 / 191** | 1.64 | 2 m 29 s |
| macmini | `0` | **191 / 191** | 1.80 | 1 m 58 s |

The first Windows `Http3*` run with the offload unset, started immediately after the fifth class run, failed 2 and skipped 3. The same filter rerun with the machine otherwise idle passed 191 of 191, and the offload `0` run passed 191 of 191 on its first attempt. Those two failures did not come back.

## Phase 0b Step 2: H3 RPS managed against platform

Measurement and recording only. No product code, no test, and no benchmark-configuration change; no PR opened or reopened, no `develop` merge, and no merge of any kind. Branch `feat/managed-tls-quic-stack` at `0f7466426`, tree clean at the start. Release target 9.0.0. Paired, alternated A/B on one probe binary: the baseline side with no flag and the candidate side with `--managed-stack`, five pairs per arm per host, medians with a 95% Student-t interval on the paired ratios.

**Method.** One `RpsLoadProbe` built from `0f7466426` per host and run in the same tree on both sides, so the harness cannot drift between the arms. `--ramp --mode <arm> --concurrency 64 --warmup-sec 2 --duration-sec 6 --repeats 1 --no-stop-on-slo-fail`, `/tmp`-free results directories, one measurement at a time. The idle gate ran before **every** timed run and its reading is recorded per run in each arm's `manifest.json`: the forbidden set (`RpsLoadProbe`, `dotnet-trace`, `dotnet-dump`, `dotnet-gcdump`, `twp-yarp`, `BenchmarkDotNet`) must be empty and the one-minute load under 2.0, and a run that could not pass after a bounded wait was recorded as a refusal and **not measured**, never as a pass. linuxmini (Ubuntu 26.04.1, 12 logical CPUs, `powersave`, `perf_event_paranoid` -1, `$HOME/.dotnet` on `PATH` and in `DOTNET_ROOT`, detached worktree `~/work/p0b2-h3rps`; the shared `~/work/twp` was not stashed, reset, checked out, or cleaned). macOS (`MacMini`, 8 logical CPUs, native `~/.dotnet/dotnet`, `DYLD_LIBRARY_PATH=/opt/homebrew/lib` per launch only). Windows 11 build 26300 (12 logical processors) launched as `dotnet <path>\RpsLoadProbe.dll` so the pre-allowed `dotnet.exe` firewall identity is the one that listens; no `.exe` was staged and no prompt appeared. CPU per request is `proxy_cpu_avg_pct × logical CPUs / 100 / rps` in microseconds.

**Verdict: every H3 row fails on every OS where it could be measured, and the cause is one defect, not a CPU cost.** The managed arms are not slower by a few percent. They are capped at **exactly 16 requests per client connection** and then go silent. The cap is the advertised `initial_max_streams_bidi = 16`, which the managed stack never raises.

### The defect, located in the product

`src/Titanium.Quic/Internal/QuicConnectionSession.cs` advertises `InitialMaxStreamsBidi = maxStreamsBidi` with the default `16` (`Parameters`, about line 1047). `QuicFlow.SetLocal` copies that into `_localMaxBidi` and `SetPeer` copies the peer's into `_peerMaxBidi` (`QuicFlow.cs` about lines 129 and 139), and **nothing ever raises either field**. `QuicHandshake.GrantStreamCredit` writes a `MAX_DATA` and a `MAX_STREAM_DATA` frame and no `MAX_STREAMS` frame, and `QuicFlow.Grant` raises `_localMaxData` and the per-stream receive limit only. On the receive side the frame dispatcher has `MaxData` (about line 918) and `MaxStreamData` (about line 925) cases and **no `MaxStreams` case**, so a peer's `MAX_STREAMS` is parsed by `QuicFrameReader` and then discarded. `QuicFrameKind.MaxStreams` is written by `QuicFrameWriter`, but no call site ever constructs that frame. The result is a hard ceiling of 16 bidirectional streams per connection for the life of the connection: a client that opens a 17th stream is refused with `STREAMS_BLOCKED` forever, and HTTP/3 keep-alive traffic over one connection stops after 16 requests. The platform stack returns the credit and the same client runs indefinitely.

**What that looks like from the outside**, from the `reverse-http3-cleartext` managed runs: `ok` is **768** on every single Windows and linuxmini pair, and 768 is exactly `48 client connections × 16`. On linuxmini at c=1 the count is 16 and the run then sits until the client's 30 s `HttpClient` timeout. The UDP datagram counters on the box freeze with it: 20 s of managed traffic moved 142 datagrams in and 142 out, against 878,000 each way for the platform arm in the same window. The proxy child's CPU falls to 1–3% of one core. This is a stalled connection, not a slow path, which is why the per-request CPU figures below are meaningless as CPU: they are a fixed 6 s run divided by 768 completed requests.

### Per-OS tables

**Windows 11 (12 logical CPUs).** Five alternating pairs per arm, gate reading before each run shown as a range over the ten runs.

| Arm | Mode | RPS platform (median) | RPS managed (median) | RPS ratio (managed/platform) | 95% interval | CPU/req platform → managed | p99 platform → managed | RSS platform → managed | Errors | Verdict |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| h3-h1c | `reverse-http3-cleartext` | 38,059 | 127.9 | **0.0034** | [0.0032, 0.0035] | 133.9 → 1,398.0 µs | 4.58 → 50.66 ms | 133.4 → 152.1 MB | 0 | **FAIL** |
| h3-h2c | `reverse-http3-to-h2c` | 48,479 | 127.8 | **0.0026** | [0.0025, 0.0027] | 111.5 → 1,172.8 µs | 4.20 → 51.01 ms | 145.9 → 155.0 MB | 0 | **FAIL** |
| h1c-h3 | `reverse-http1-plain-to-http3` | 33,690 (c=8) | 9,656 (c=8) | **0.2866** | [0.2713, 0.2994] | 141.0 → 588.3 µs | 0.57 → 2.79 ms | 85.7 → 170.5 MB | 0 | **FAIL** |
| h2c-h3 | `reverse-h2c-to-h3` | 32,228 (c=8) | 9,452 (c=8) | **0.2933** | [0.2806, 0.3079] | 152.4 → 640.2 µs | 0.73 → 2.83 ms | 108.5 → 197.3 MB | 0 | **FAIL** |

`h1c-h3` could not be measured at c=64 on Windows: both sides returned `rps=0` with `err%=100` and 0 completed requests on all ten runs, so the row is recorded at **c=8** where both sides run and the pairing is real. `h2c-h3` at c=64 had a platform baseline of 0 RPS in three of five pairs (same `0 completed, 0 errors` shape) while the managed side ran, so that c=64 ratio was discarded and the row was re-run at c=8, five clean pairs. The two c=8 rows are the honest Windows numbers for those arms.

**linuxmini (Ubuntu 26.04.1, 12 logical CPUs, `powersave`).** Five alternating pairs per arm, all gate-accepted at load1 1.17–1.99 with a clean scan.

| Arm | Mode | RPS platform (median) | RPS managed (median) | RPS ratio | 95% interval | CPU/req platform → managed | p99 platform → managed | RSS platform → managed | Errors | Verdict |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| h3-h1c | `reverse-http3-cleartext` | 42,907 | 127.9 | **0.0030** | [0.0029, 0.0032] | 131.6 → 2,814.7 µs | 6.88 → 29.95 ms | 209.0 → 168.8 MB | 0 | **FAIL** |
| h3-h2c | `reverse-http3-to-h2c` | 44,634 | 127.9 | **0.0029** | [0.0028, 0.0030] | 130.3 → 2,598.9 µs | 6.56 → 29.11 ms | 215.2 → 169.6 MB | 0 | **FAIL** |
| h1c-h3 | `reverse-http1-plain-to-http3` | 64,875 | 8,788 | **0.1343** | [0.1207, 0.1433] | 76.2 → 866.7 µs | 2.14 → 16.59 ms | 141.0 → 231.3 MB | **5,407** | **FAIL** |
| h2c-h3 | `reverse-h2c-to-h3` | 60,449 | 8,801 | **0.1427** | [0.1260, 0.1595] | 79.5 → 854.2 µs | 2.48 → 15.39 ms | 213.6 → 258.6 MB | **4,774** | **FAIL** |

Both `*-h3` rows carry **non-zero errors on linuxmini and zero on Windows**, which is its own finding: the managed client legs (`h1c-h3`, `h2c-h3`) open more than 16 streams across 48–64 connections, and on Linux they surface as request failures (351–1,494 per run) rather than a silent stall. On Windows the same arms complete every request they attempt.

**macOS (MacMini, 8 logical CPUs): NOT MEASURED.** The host could not be brought under the gate at any point in a window of about three hours. The `.NET 11` Kestrel/Network.framework repro that the plan said was wrapping up kept restarting on a 60 s cadence (`/tmp/mac-nw-repro/kestrel/bin/Release/net11.0/KestrelRepro.dll --listen ... --load ...`), two processes at 300–340% CPU each. Load1 read 29.4 at the start, decayed to 2.91 once, then climbed back to 13–15 within three minutes; it was 9.5 and 13.4 on the last two checks. Two candidate `h3-h1c` baseline runs did pass the gate and were recorded — 18,103 RPS at load1 1.80 — but every managed-side attempt in that window was refused at load1 13.36 and 13.97, so **no pair completed and no macOS ratio exists**. That row is recorded as NOT MEASURED with this reason, not as a pass and not as a failure. The Windows and linuxmini results already settle the gate.

### Which rows needed QUIC-only isolation, and what changed

Every row sits below 0.98, and three of the four are far below 1.00, so all four were isolated. `--managed-stack` turns on managed TLS **and** managed QUIC together, and the plan's warning is real but points the other way here: isolation shows the loss is entirely QUIC, and TLS is not hiding anything.

Measured on linuxmini with the same gate, `reverse-http1-tls` (an H1 TLS terminate arm with no QUIC in it at all): platform **105,244 RPS** at 39.2% CPU, managed **107,992 RPS** at 39.5% CPU. Managed TLS is **+2.6%** on this arm, which reproduces the direction the plan describes. Substituting that into the mixed rows cannot rescue them: with TLS contributing a small gain, the QUIC leg has to be carrying more than the whole measured loss. The isolation therefore **confirms** rather than explains away the H3 result, and no row's verdict changes. Stated plainly: the managed-TLS component is neutral-to-positive, the managed-QUIC component is a stream-credit defect that costs a factor of 7 to 300 depending on the arm, and re-running any row with TLS held constant would leave it failing.

### Host interference, recorded

linuxmini was quiet for the accepted runs (load1 1.17–1.99, clean scans) but was **not** free for the whole unit: another unit ran `~/yarp-p0/lin-ab.sh h2tls-h1c-early64k compare-arch` on it for over twenty minutes, driving load1 to 12.8–15.2. The first linuxmini attempt was refused run after run by the gate (49 attempts on the first run, all refused) and was abandoned rather than measured; the numbers above come from the later window after that job finished. macmini was never quiet. A separate `twp-yarp` A/B on Windows was **not** present; Windows was clean at 0–18% processor load on every gated run. Both remote hosts carried the shared-checkout probe from other units (`~/work/twp-yarp`), so the "one measurement at a time" rule was enforced by the gate rather than assumed.

**Verdict.** No H3 row passes on any OS. Windows: 0 of 4. linuxmini: 0 of 4. macOS: 0 of 4 measured, 4 not measured. The worst row is `h3-h2c` on Windows at **0.0026** (127.8 against 48,479 RPS), and by ratio the worst is the same arm on Windows; the worst absolute RPS is 127.8 on both `*-h3` arms on both hosts. CPU per request is 4.0× to 20.1× the platform's on the rows that can be compared, against a 1.15× gate, and the error counts are 5,407 and 4,774 on the two linuxmini client-leg arms against a gate of zero. The overall gate **fails**. The single blocking defect is the missing `MAX_STREAMS` raise in the managed QUIC stack; it is a product bug on the H3 path, not a CPU property of the managed stack, and Phase 0b Step 1's 1.47× active-CPU figure is not what this measurement is seeing.

### MAX_STREAMS credit, fixed 2026-12-05

The measurement above stands. The defect it names is fixed in `ac12d4542`, with the regression in `f644681fb`. The same write-up is in `src/Titanium.Quic/design/MAX-STREAMS.md` and bug ledger row BH2-10.

`QuicConnectionSession.Parameters` advertises `initial_max_streams_bidi` = 16. `QuicFlow` copied that into `_localMaxBidi` and `_peerMaxBidi` once and never raised either value. The `MAX_STREAMS` frame type existed and nothing constructed, emitted, or dispatched it. A managed HTTP/3 connection therefore stopped after exactly 16 requests: `ok = 768` at concurrency 64 is 48 connections times 16, and at concurrency 1 the 16th request was followed by a 30 second client timeout with the UDP counters frozen.

**Credit policy.** The advertised cumulative limit for each stream type starts at the transport parameter and increases by one for each retired peer-initiated stream of that type, capped at 2^60. A peer-initiated stream is retired when both directions are terminal; a unidirectional peer stream needs only the receive side. Locally initiated streams are not retired, because they count against the peer's limit and the peer is the endpoint that grants them. A `MAX_STREAMS` frame is sent only when the new cumulative value is strictly greater than the last advertised value. The transport parameter counts as already advertised, so the first bidirectional frame is 17 and the value never decreases.

This is fingerprint-neutral. `initial_max_streams_bidi` and `initial_max_streams_uni` stay 16, and the handshake, the transport parameters, and every other wire-visible default are unchanged. The only new bytes are the `MAX_STREAMS` frames RFC 9000 section 4.6 requires after a stream closes. A received limit above 2^60 closes with `FRAME_ENCODING_ERROR` (0x07). A received limit that does not increase is ignored, which is what the specification requires when an older frame is reordered or retransmitted. A decrease is not a connection error.

The frame is emitted from the same staging path as `MAX_DATA` and `MAX_STREAM_DATA`. Small HTTP/3 requests never extend the byte window, so retirement also emits on stream close. When the final offset is staged alone, the credit frame is appended to that same packet so the peer applies it before opening the next stream.

**Tests.** `APeerMaxStreamsRaisesTheLocalOpenLimit` (a peer frame raises what the local side may open). `AClosedStreamEmitsAHigherMaxStreams` (closing streams emits a value that steps upward and never decreases, and the handshake still decodes 16). `AMaxStreamsAboveTheLimitIsRejectedAndALowerLimitIsIgnored` (above 2^60 closes with 0x07; a lower or equal limit is ignored and the connection stays open). `OneConnectionCarriesThirtyTwoSequentialRequests` carries 32 sequential request and response streams on one managed loopback connection. Before the fix the 17th `OpenOutboundStreamAsync` throws because the peer limit stays at 16.

**Matrix.** `Titanium.Quic.Tests` with the slow and perf categories excluded is 268 tests. `ManagedHttp3ProxyTests` has 6 tests, so each of the five consecutive runs is 6 of 6. The `Http3` filter is 191 tests. Loopback ephemeral ports only.

Windows, with wildcard bind allowed for the HTTP/3 runs: QUIC unit 268 of 268 offload unset (11 seconds) and 268 of 268 with `TITANIUM_UDP_OFFLOAD=0` (21 seconds). Five consecutive `ManagedHttp3ProxyTests` runs at offload 0, each 6 of 6, in 39, 38, 38, 38, and 51 seconds. `Http3` filter 191 of 191 offload unset (2 minutes 41 seconds) and 191 of 191 at offload 0 (2 minutes 39 seconds).

linuxmini, separate worktree `~/work/twp-maxstreams` at `f644681fb`, governor `powersave`, `perf_event_paranoid` -1, shared checkout left untouched: QUIC unit 268 of 268 offload unset at load1 0.17 (10 seconds) and 268 of 268 at offload 0, load1 0.46 (9 seconds). Five consecutive `ManagedHttp3ProxyTests` runs at offload 0, each 6 of 6. Load1 before those runs was 0.49, 2.55, 1.84, 1.04, and 1.12. Run 2 started at 2.55 because the previous run's build had not decayed, and it still passed. `Http3` filter 191 of 191 offload unset at load1 0.61 (1 minute 15 seconds) and 191 of 191 at offload 0, load1 0.80 (1 minute 9 seconds).

macOS, MacMini (Darwin 25.6.0, arm64), checkout `~/work/twp` fast-forwarded to `baa11e82d` and clean, the native `~/.dotnet/dotnet` 10.0.404 with `DYLD_LIBRARY_PATH=/opt/homebrew/lib` set per launch (the `dotnet@10` bash wrapper was not used, because SIP strips the variable), one `dotnet test` at a time, `sysctl vm.loadavg` load1 re-read until it fell to 2.0 or below before every run: QUIC unit 268 of 268 offload unset at load1 1.98 (21 seconds) and 268 of 268 at offload 0, load1 1.92 (23 seconds). Five consecutive `ManagedHttp3ProxyTests` runs at offload 0, each 6 of 6, in 48, 35, 39, 47, and 35 seconds; load1 before those five was 1.98, 1.69, 1.71, 1.67, and 1.74. `Http3` filter 191 of 191 offload unset at load1 1.30 (2 minutes 4 seconds) and 191 of 191 at offload 0, load1 1.68 (1 minute 55 seconds). Nothing was skipped in any run. The host had been unusable for this earlier in the day: a .NET 11 Kestrel repro under `/tmp/mac-nw-repro/kestrel` held it near load1 7. Once that was gone the measured cost of a build alone spiked load1 to about 9, so each run above waited for the decay rather than starting on it.

## Phase 0b Step 2 (re-run on the MAX_STREAMS fix)

Measurement and recording only: no product code, no test, and no benchmark-configuration change; no PR opened or reopened, no `develop` merge, and no merge of any kind. Branch `feat/managed-tls-quic-stack` at `f70864a8a`, tree clean at the start (`git status --short` empty). Release target 9.0.0. This is the same four-arm, paired, alternated A/B as the block above, re-run on the tree that contains the `MAX_STREAMS` credit fix (`ac12d4542`, regression `f644681fb`), because the earlier run measured a connection that died at 16 requests and its ratios were not a performance result.

**Why a re-run was needed.** The earlier run returned 0 of 4 rows on Windows and 0 of 4 on linuxmini with 10,181 errors. That was not a throughput result: the managed QUIC stack never raised `MAX_STREAMS`, so an HTTP/3 connection died after exactly 16 requests (`ok = 768` = 48 connections × 16). The fix at `ac12d4542` grows the cumulative limit by one per retired peer stream and emits `MAX_STREAMS` only when it strictly increases, while the handshake still advertises 16, so it is fingerprint-neutral. `Titanium.Quic.Tests` 268 of 268, `ManagedHttp3ProxyTests` 6 of 6 five consecutive times, and the `Http3*` filter 191 of 191 had already been recorded on all three operating systems in both offload states.

**Method.** One `RpsLoadProbe` per host, built from `f70864a8a` in a detached worktree (`~/work/step2b-maxstreams` on linuxmini and macmini, the same tree on Windows), the same binary on both sides of every pair, baseline with no flag and candidate with `--managed-stack`. `--ramp --mode <arm> --concurrency 64 --warmup-sec 2 --duration-sec 6 --repeats 1 --no-stop-on-slo-fail`. Five alternating pairs per arm per host, with the side order counterbalanced per pair (`baseline,managed` on odd pairs and `managed,baseline` on even pairs) so linear drift cancels; every row records its side order, its idle-gate reading, and its gate attempt count. The idle gate ran before **every** timed run: the forbidden set (`RpsLoadProbe`, `dotnet-trace`, `dotnet-dump`, `dotnet-gcdump`, `twp-yarp`, `BenchmarkDotNet`) had to be empty and load1 under 2.0, with up to 36 attempts at 10 s; a run that could not pass was written as `REFUSED` and never as a pass. No run in this unit was refused. CPU per request is `proxy_cpu_avg_pct × logical CPUs / 100 / rps` in microseconds, the same convention as the block above. Results: `~/p0b2-matrix/rows.csv` on each host (linuxmini, macmini) and `%USERPROFILE%\p0b2-matrix\rows.csv` on Windows; isolation in `~/p0b2-tls-iso/` and `%USERPROFILE%\p0b2-tls-iso\`.

**Host order and state.** linuxmini first (Ubuntu 26.04.1, 12 logical CPUs, governor `powersave` left as it was, `perf_event_paranoid` -1, `$HOME/.dotnet` on `PATH` and in `DOTNET_ROOT`, detached worktree; the shared `~/work/twp` was never stashed, reset, checked out, or cleaned). Then macmini (`MacMini`, Darwin 25.6.0 arm64, 8 logical CPUs, native `~/.dotnet/dotnet` 10.0.404, `DYLD_LIBRARY_PATH=/opt/homebrew/lib` set per launch only). Then Windows 11 build 26300 (12 logical processors), always launched as `dotnet <path>\RpsLoadProbe.dll` so the pre-allowed `dotnet.exe` firewall identity owns the UDP listener; no `.exe` was staged and no prompt appeared. One measurement per host at a time; the three hosts ran concurrently with each other, which is what the plan asks for.

**Errors are zero on every arm of every host.** That is the point of the re-run: the 16-request cap is gone. At concurrency 64 the managed side now completes tens of thousands of requests per run instead of 768, on every arm, with `errors=0` and `err%=0.000` in all 98 measured runs (40 linuxmini, 40 Windows, 18 macOS). What the numbers below show is a different problem, and it is not the stream cap.

### Per-OS tables

**linuxmini (Ubuntu 26.04.1, 12 logical CPUs, `powersave`), five alternating pairs per arm at c=64.** Gate readings before the runs ranged over load1 0.88–1.99 with a clean scan; every run accepted on the first gate attempt except where recorded.

| Arm | Mode | RPS platform (median) | RPS managed (median) | Ratio managed/platform | 95% interval | CPU/req platform → managed (µs) | p99 platform → managed (ms) | RSS platform → managed (MB) | Errors | Gate |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `h3-h1c` | `reverse-http3-cleartext` | 43,342 | 538.8 | **0.0123** | [0.0099, 0.0156] | 131.6 → 6,916.4 | 6.99 → 30.26 | 223.7 → 399.9 | 0 | **FAIL** |
| `h3-h2c` | `reverse-http3-to-h2c` | 43,853 | 512.3 | **0.0117** | [0.0108, 0.0128] | 132.9 → 7,882.1 | 7.02 → 30.34 | 220.5 → 400.1 | 0 | **FAIL** |
| `h1c-h3` | `reverse-http1-plain-to-http3` | 65,619 | 632.1 | **0.0096** | [0.0092, 0.0099] | 75.3 → 9,901.8 | 2.09 → 339.04 | 145.6 → 361.5 | 0 | **FAIL** |
| `h2c-h3` | `reverse-h2c-to-h3` | 60,873 | 633.2 | **0.0104** | [0.0101, 0.0107] | 77.1 → 9,733.9 | 2.41 → 337.71 | 227.6 → 403.6 | 0 | **FAIL** |

**Windows 11 build 26300 (12 logical CPUs), five alternating pairs per arm at c=64.** Gate readings 0.00–1.56 with a clean scan; every run accepted on its first or second gate attempt.

| Arm | Mode | RPS platform (median) | RPS managed (median) | Ratio managed/platform | 95% interval | CPU/req platform → managed (µs) | p99 platform → managed (ms) | RSS platform → managed (MB) | Errors | Gate |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `h3-h1c` | `reverse-http3-cleartext` | 39,565 | 929.9 | **0.0247** | [0.0208, 0.0309] | 139.3 → 1,089.6 | 4.95 → 60.06 | 140.1 → 464.5 | 0 | **FAIL** |
| `h3-h2c` | `reverse-http3-to-h2c` | 47,883 | 945.7 | **0.0198** | [0.0178, 0.0225] | 108.6 → 1,247.3 | 4.55 → 66.54 | 145.2 → 495.6 | 0 | **FAIL** |
| `h1c-h3` | `reverse-http1-plain-to-http3` | 85,236 | 549.0 | **0.0064** | [0.0059, 0.0071] | 68.4 → 6,365.0 | 1.59 → 161.93 | 135.0 → 308.6 | 0 | **FAIL** |
| `h2c-h3` | `reverse-h2c-to-h3` | 79,137 | 544.7 | **0.0069** | [0.0067, 0.0072] | 69.7 → 6,335.0 | 2.07 → 257.94 | 193.3 → 340.9 | 0 | **FAIL** |

**macOS (MacMini, 8 logical CPUs).** `h3-h1c` completed five pairs and `h3-h2c` four within the window; `h1c-h3` and `h2c-h3` did not start. Every accepted run had load1 1.25–1.98 with a clean scan. Both arms that completed fail by a factor of about 17–18, the same order as the other hosts.

| Arm | Mode | Pairs | RPS platform (median) | RPS managed (median) | Ratio managed/platform | 95% interval | CPU/req platform → managed (µs) | p99 platform → managed (ms) | RSS platform → managed (MB) | Errors | Gate |
| --- | --- | ---: | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `h3-h1c` | `reverse-http3-cleartext` | 5 | 17,684 | 959.6 | **0.0540** | [0.0393, 0.0825] | 220.3 → 3,979.2 | 6.16 → 85.11 | 277.4 → 664.6 | 0 | **FAIL** |
| `h3-h2c` | `reverse-http3-to-h2c` | 4 | 17,845 | 1,026.2 | **0.0576** | [0.0480, 0.0674] | 230.1 → 3,688.8 | 6.22 → 96.36 | 197.8 → 711.3 | 0 | **FAIL** |
| `h1c-h3` | `reverse-http1-plain-to-http3` | 0 | — | — | **NOT MEASURED** | — | — | — | — | — | **NOT MEASURED** |
| `h2c-h3` | `reverse-h2c-to-h3` | 0 | — | — | **NOT MEASURED** | — | — | — | — | — | **NOT MEASURED** |

On macOS the two client-leg arms were not reached. The host's idle load sits at 1.2–2.0 and each run's own decay keeps it above the 2.0 gate for tens of minutes, so `h3-h1c` and `h3-h2c` consumed the window and `h3-h2c` stopped at four of the five planned pairs. The two client-leg arms are recorded as NOT MEASURED with that reason, not as a pass and not as a failure, and they would not change the gate: the two macOS rows that did complete fail by a factor of 17 and 18, and the same arms fail by 104× and 145× on linuxmini and 156× and 145× on Windows.

### What the re-run actually shows

The failure mode is not the one the previous block recorded, and the difference is visible in the same CSV columns.

The stream cap is gone: `ok` is no longer 768, `errors` is 0, and the managed side serves tens of thousands of requests per six-second window. What remains is a **per-connection throughput ceiling of roughly ten requests per second per connection**, which is the same on every arm and every host:

| Host | Arm | Connections | Platform req/conn/s | Managed req/conn/s | Managed ms per request per connection |
| --- | --- | ---: | ---: | ---: | ---: |
| linuxmini | `h3-h1c` | 48 | 903.0 | 11.2 | 89.1 |
| linuxmini | `h3-h2c` | 48 | 913.6 | 10.7 | 93.7 |
| Windows | `h3-h1c` | 48 | 824.3 | 19.4 | 51.6 |
| Windows | `h2c-h3` | 48 | 1,648.7 | 11.3 | 88.1 |
| macmini | `h3-h1c` | 32 | 552.6 | 30.0 | 33.3 |

Throughput therefore scales with the number of client connections, not with concurrency: a concurrency sweep of `reverse-http3-cleartext` on linuxmini with the same binary gives platform 9,208 RPS at c=1, 14,376 at c=2, 20,833 at c=4, 25,771 at c=8, 34,094 at c=16, 38,700 at c=32 and 43,090 at c=64, against managed 34.8, 93.0, 84.3, 104.8, 131.5, 236.3 and 583. At c=1 the managed side does 34.8 requests per second, which is one request every 28.7 ms.

**The latency split localises it.** At c=1 the managed run reports `p50 = 0.26 ms` but `p99 = 26.29 ms` and `max = 39.39 ms`; the same shape repeats at every concurrency (`p50` 0.5–5 ms, `p99` 25–30 ms on the linuxmini terminate arms, 320–355 ms on the linuxmini client legs). A request that has been issued completes in a quarter of a millisecond, and then the next one waits about 25 ms. The waiting is between requests, on the client's next `OpenOutboundStreamAsync`, not inside the request. 25 ms is exactly `QuicLossRecovery.MaxAckDelay` (`TimeSpan.FromMilliseconds(25)`), which is the deadline `QuicHandshake` arms for a 1-RTT acknowledgement when `_applicationUnacked` is below `AckThreshold()` (two), and it is also the term `PtoPeriod(includeAckDelay: true)` adds. So the managed listener is leaving an acknowledgement, or the stream credit that rides with it, on the 25 ms deadline instead of sending it as the request completes. This unit is measurement only and did not chase the fix; the observation is recorded here because it is what the numbers say, and because it is a different defect from the one that caused the previous failure.

**CPU per request confirms it is a stall, not a cost.** The managed proxy spends 6,900–9,900 µs of CPU per completed request on linuxmini against 75–133 µs on the platform side, a 53× to 131× ratio against a 1.15× gate. It is not doing that work on the request: the proxy child sits at 400–480% of one core during a run that completes only ~500 requests in six seconds (measured with `perf record -p` on the `serve-proxy` child; the top symbol was an unresolved address in the .NET runtime with `entry_SYSRETQ_unsafe_stack`, `__tls_get_addr`, `pick_task_fair` and `do_sched_yield` behind it, i.e. a spin around a syscall return and a scheduler yield rather than one hot managed frame). The `TITANIUM_UDP_OFFLOAD=0` control on linuxmini at c=8 gives 89.5 RPS against 86.2 RPS with the offload left on, so the spin is not the UDP offload path.

### QUIC-only isolation, and what changed

`--managed-stack` turns on managed TLS **and** managed QUIC together, and managed TLS is faster than `SslStream`, so on a mixed row it can mask a QUIC loss. Every row sits far below 0.98, so all four rows were isolated on the two hosts where the isolation could run, using `reverse-http1-tls` — an H1 TLS terminate arm with no QUIC in it at all — with the same paired, alternated protocol (c=32, five pairs).

| Host | Pairs | Platform RPS (median) | Managed RPS (median) | Ratio | 95% interval | CPU/req platform → managed (µs) | p99 platform → managed (ms) | Errors |
| --- | ---: | ---: | ---: | ---: | --- | ---: | ---: | ---: |
| linuxmini | 5 | 98,136 | 100,683 | **1.026** | [0.971, 1.129] | 45.2 → 42.9 | 1.03 → 0.98 | 0 |
| Windows | 5 | 96,532 | 101,397 | **1.050** | [0.939, 1.217] | 53.9 → 52.1 | 0.95 → 0.86 | 0 |

Per-pair ratios on linuxmini: 1.025, 1.162, 1.033, 1.004, 1.026. On Windows: 1.050, 0.966, 1.244, 0.999, 1.131. Not one pair is materially slower, and the median is faster on both hosts with a CPU/req ratio below 1.0.

**What changed: nothing in any verdict.** The TLS half of `--managed-stack` is neutral-to-positive (1.03× and 1.05×, CPU/req 0.95× and 0.97×), so it cannot be hiding the loss. The entire loss is in the QUIC half, which is where the 25 ms acknowledgement deadline and the ~10 requests per second per connection sit. Rows isolated: `h3-h1c`, `h3-h2c`, `h1c-h3`, `h2c-h3` on linuxmini and Windows; on macOS the isolation was not run because the two arms that completed already fail by a factor of 16 to 18 and the isolation could not change a verdict.

### Per-row gate verdict

Gate: RPS ratio at least 1.00, or 0.98–1.00 with overlapping 95% intervals; **and** CPU/req not above 1.15× platform; errors 0; p99 and RSS no worse.

| OS | Arm | Ratio | Ratio gate | CPU/req × | CPU gate | Errors | p99 gate | RSS gate | Verdict |
| --- | --- | ---: | --- | ---: | --- | ---: | --- | --- | --- |
| linuxmini | `h3-h1c` | 0.0123 | miss | 52.5× | miss | 0 | miss | miss | **FAIL** |
| linuxmini | `h3-h2c` | 0.0117 | miss | 59.3× | miss | 0 | miss | miss | **FAIL** |
| linuxmini | `h1c-h3` | 0.0096 | miss | 131.5× | miss | 0 | miss | miss | **FAIL** |
| linuxmini | `h2c-h3` | 0.0104 | miss | 126.3× | miss | 0 | miss | miss | **FAIL** |
| Windows | `h3-h1c` | 0.0247 | miss | 7.8× | miss | 0 | miss | miss | **FAIL** |
| Windows | `h3-h2c` | 0.0198 | miss | 11.5× | miss | 0 | miss | miss | **FAIL** |
| Windows | `h1c-h3` | 0.0064 | miss | 93.1× | miss | 0 | miss | miss | **FAIL** |
| Windows | `h2c-h3` | 0.0069 | miss | 90.8× | miss | 0 | miss | miss | **FAIL** |
| macOS | `h3-h1c` | 0.0540 | miss | 18.1× | miss | 0 | miss | miss | **FAIL** |
| macOS | `h3-h2c` | 0.0576 | miss | 16.0× | miss | 0 | miss | miss | **FAIL** |
| macOS | `h1c-h3` | — | — | — | — | — | — | — | **NOT MEASURED** |
| macOS | `h2c-h3` | — | — | — | — | — | — | — | **NOT MEASURED** |

**Overall gate: FAIL.** Windows 0 of 4, linuxmini 0 of 4, macOS 0 of 2 measured and 2 not measured. No H3 row passes on any OS. The worst row is `h1c-h3` on Windows at **0.0064** (549.0 against 85,236 RPS, CPU/req 6,365.0 against 68.4 µs, p99 161.93 against 1.59 ms, RSS 308.6 against 135.0 MB). The highest CPU/req ratio is **131.5×**, `h1c-h3` on linuxmini (9,901.8 against 75.3 µs). Total errors across all measured runs: **0**.

**What this does and does not say.** The blocking defect of the previous run — the missing `MAX_STREAMS` raise, which capped a managed HTTP/3 connection at 16 requests — is fixed and verified by this run: zero errors, `ok` in the tens of thousands, and the `OneConnectionCarriesThirtyTwoSequentialRequests` and `AClosedStreamEmitsAHigherMaxStreams` tests. What this run finds instead is that a managed HTTP/3 connection still serves only about ten requests per second, with the wait falling between requests on a ~25 ms deadline that matches `MaxAckDelay`, and with the proxy child spinning at 400–480% of one core while it waits. Every H3 row therefore still fails the managed-vs-platform gate by a factor of 16 to 156 on RPS and by 7.8× to 131× on CPU per request. This is a product finding on the H3 path, not the managed-CPU property that Phase 0b Step 1 measured, and the QUIC-only isolation above shows the TLS half is not responsible.

### Acknowledgement ride, and why the gate is still blocked

The 25 ms gap was measured before any product change, on Windows, with a one-connection HTTP/3 client and the acknowledgement probe. Two samples decided the mechanism.

The 25 ms wait is the client being held, not a datagram sitting in the socket. A listener arm of `delayMs=24.55` with `queued=0` and `unacked=1` woke on the timer at `waitedMs=24.55` with `queuedAtTimer=0`, and only then logged `due-ack unacked=1`. `finish-stream` ran while `unacked=1` and the deadline was still about 24 ms, so the FIN left without the acknowledgement. The peer had not sent the next datagram. Raising the acknowledgement frequency or shrinking `MaxAckDelay` would hide that. The existing rule is that an in-order acknowledgement waits for the delay or rides in a packet that is already going out. `FinishStream`, `GrantStreamCredit`, and the other 1-RTT sends did not go through `StageReady`, so they did not ride.

There is a separate wake race, and it is the spin. An arm of `delayMs=0.90` with `queued=40` and `carried=0` woke on the timer at `waitedMs=0.48` with `queuedAtTimer=138`. A brand-new receive was posted while bytes were already queued, and a sub-millisecond cancel won. Under load `NextTimeout` is often below 1 ms or already due (`nextInMs=-0.22`) because the pace timer is due while `drain-blocked inFlight` sits around 17,000 bytes. Each pass is a send, a timer cancel, and a yield. That is the 400% pattern: several threads in that loop, not one 25 ms sleep.

The ride is in `SealAndStage`. A 1-RTT packet that is not a path-MTU probe and does not already start with an ACK frame carries the pending application acknowledgement and clears the deadline. The threshold stays 2. `MaxAckDelay` stays 25 ms. A packet that does not fit with the extra bytes is sealed without it. The listener and the client post the receive before arming the timer, and a receive that has already completed is not cancelled. That is the wake fix. It is not a poll thread.

`APendingAcknowledgementRidesInTheNextPacket` failed on the unfixed code (`AckDeadline` still set after `SendKeepAlive`) and passes after. `SequentialSyntheticGets_AreNotSerializedBehindAckDelay`, 30 sequential HTTP/3 requests on one connection, took 318.73 ms before the ride and 148.80 ms after, of which the first request was the handshake at 119.83 ms and the steady requests were 0.20–0.40 ms. That is materially under 30 × 25 ms. `AKeepAlivePreventsTheIdleTimeout` now advances the clock to the send time before building the keepalive, so a ridden acknowledgement is not sealed two seconds early and reported as round-trip time.

The benchmark client is a different wait. After the ride, Windows `h3-h1c` at concurrency 64 was 6,056 RPS against a platform run of 38,736 (ratio 0.156), p50 9.2 ms, p99 33.8 ms, errors 0, CPU 24.4% against 43.7% on 12 logical processors. At concurrency 1 the same arm was 12–27 RPS with p50 0.3–0.5 ms and max under 11 ms: the request itself is a fraction of a millisecond and the gap sits outside the sample. A keepalive PING inserted on the idle path, which is ack-eliciting and exempt from the congestion window, raised that concurrency-1 run from 18 RPS to 1,211 RPS (p50 0.7 ms, p99 2.2 ms, 4,852 ok, 0 errors). That PING is a mask. It was not kept. The acknowledgement threshold is still 2 and `MaxAckDelay` is still 25 ms. The full four-arm matrix was not re-run: the Windows `h3-h1c` pair already misses 0.98 by a factor of six, and the change that closes the remaining gap is the keepalive that was removed.

| OS | Arm | Platform RPS | Managed RPS | Ratio | p50 / p99 ms | Errors | Note |
| --- | --- | ---: | ---: | ---: | --- | ---: | --- |
| Windows | `h3-h1c` c=64 | 38,736 | 6,056 | 0.156 | 9.2 / 33.8 | 0 | one pair, after the ride, before any keepalive |
| Windows | `h3-h1c` c=1 | — | 12–27 | — | 0.3 / 7.9 | 0 | gap is outside the sample |
| Windows | `h3-h1c` c=1 + PING | — | 1,211 | — | 0.7 / 2.2 | 0 | experiment only, not shipped |

### The remaining per-connection ceiling, measured before the fix

The ride left a ceiling that scales with connections, not with concurrency. The numbers above are the before state: Windows `h3-h1c` at concurrency 64 is 6,056 against 38,736 (0.156), and at concurrency 1 the same arm is 12–27 requests per second with p50 0.3–0.5 ms. linuxmini, platform against managed: c=1 9,208 vs 34.8, c=4 20,833 vs 84.3, c=16 34,094 vs 131.5, c=64 43,090 vs 583.

Counters on one HttpClient connection, printed at each finished request, decided the mechanism. It is queued-but-slept, then a probe timer that stays due. It is not an empty socket and a slow client.

Before either change, 64 sequential requests took 1,597.80 ms, about 25 ms each. A later run with the same counters completed 57 of 64 inside a 5 s budget: `armQ=6`, `arm0=469`, `wakeTQ=25`, `wakeT0=303`, `wakeD=148`, `fin=57`, `finBlk=15`, and the due timer was `loss` 42 times and `pace` 15 times. `wakeTQ` is a timer wake while the socket already held bytes. An earlier arm of 0.90 ms with 40 bytes queued woke on the timer at 0.48 ms with 138 bytes still queued. The receive and the timer shared one token, so the timer cancelled a receive that had already copied the next datagram.

Stopping that cancel (the receive stays posted on the shutdown token, and `QuicReceiveRace` only races a delay) dropped `wakeTQ` to 0. The burst still hung: `wakeT0=2470`, `fin=52`, `finBlk=15`, due timer `loss` 37 times. The past deadline was an Initial probe timeout after the handshake was confirmed: `f=1/0/0`, `age0=114`, `confirmed=True`, then the Initial flight grew to 13 while `age0` stayed 1–2 ms and the smoothed round trip fell to about 0.1 ms. The peer has dropped Initial keys, so those packets are never acknowledged. Their probe timeout does not include `MaxAckDelay`, so it is always the soonest timeout, the timeout path sends another Initial, and the window fills. `which=ack` was 0. The 25 ms was not a deliberate acknowledgement delay on an empty socket.

The fix is those two changes and nothing else. The posted receive is not cancelled by the deadline. When the timer wins and the receive has completed, or a datagram is already pending, that datagram is taken. When the handshake is confirmed, `OnTimeout` discards the Initial and Handshake flights and does not probe those spaces. The acknowledgement ride from the previous section stays. The threshold stays 2. `MaxAckDelay` stays 25 ms. `AcknowledgeEveryFourthInOrderPacket` stays off. No keepalive, no shorter delay, no higher acknowledgement frequency. Discarding Initial at `SendHandshakeDone` was measured as the wrong place: it removed the handshake round-trip sample, and `QuicAckDelayTests` then reported 40 ms and 45 ms where they expect about 296 ms, and a 20 ms hold was counted as round trip (`00:00:00.0200000`). That discard was removed. The timeout path is the one that runs after the sample exists.

`SequentialHttpClientGetsOnOneConnection_AreNotSerializedBehindATimer` is the regression. One HttpClient, one HTTP/3 connection, 64 sequential GETs after one warmup. Before the fix the 64 requests took 1,597.80 ms. After it, the timed loop stays under 640 ms and the steady requests are about 0.26 ms. The synthetic managed-client burst does not reproduce this, because it does not fill the window the way HttpClient does.

**Windows check after the fix, one pair, not the five-pair matrix.** The same probe command as the tables above (`--ramp --mode reverse-http3-cleartext --concurrency 64 --warmup-sec 2 --duration-sec 6 --repeats 1`), idle CPU 0.8–4.2% and a clean process scan. Platform 46,779 RPS, p50 1.2 ms, p99 2.6 ms, CPU 36.5%, RSS 102 MB, errors 0. The tree before this fix, measured twice the same way, was 12 RPS and 28 RPS (73 and 167 requests in the window): the stall is still what that tree does. After the fix the managed arm was 1,125 RPS, p50 56.1 ms, p99 110.9 ms, CPU 13.9%, RSS 441 MB, errors 0. The same arm at concurrency 1 was 1,116 RPS, p50 0.9 ms, p99 1.9 ms, errors 0. The outside gap on one connection is gone: 1,116 requests per second at 0.9 ms matches the request itself, against 12–27 before. Concurrency 64 does not go above that. One connection already fills the listener, so the ratio against the platform pair is 1,125 / 46,779 = 0.024, and CPU per request is 1,483 µs against 94 µs (15.8×). Both gates fail. The full four-arm matrix was not run: this pair already misses 0.98 by a factor of forty, and another arm would not change that.
