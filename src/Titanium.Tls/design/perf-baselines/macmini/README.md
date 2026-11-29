macmini, 2026-11-29. macOS 26.6.2 (25G83), Darwin 25.6.0, Apple M1 (8 cores, 8 logical), 16 GB RAM, .NET SDK 10.0.404, runtime 10.0.15, Arm64. BenchmarkDotNet 0.14.0, one warmup, ten iterations, one invocation, one launch, three separate Release runs.

**The platform TLS cells failed, so this folder has managed medians only.** Every `SslStream` platform cell — handshake, resumed handshake, bulk, and small exchange — threw before the first iteration:

```
System.Security.Authentication.AuthenticationException: Authentication failed, see inner exception.
 ---> System.PlatformNotSupportedException: The requested security protocol is not supported.
   at System.Net.SslProtocolsValidation.ValidateContiguous(...)
   at System.Net.Security.SslStream.AuthenticateAsClient(...)
```

The harness asks `SslStream` for `SslProtocols.Tls13` because that is the only protocol the managed stack speaks. The TLS provider on this machine cannot honour that request. A standalone probe on the same machine and runtime confirmed the boundary:

| Client request | Server request | Result |
| --- | --- | --- |
| `Tls13` | `Tls13` | `PlatformNotSupportedException`, protocol not supported |
| `Tls13` | `None` | `PlatformNotSupportedException`, protocol not supported |
| `None` | `Tls13` | `SslException`, bad protocol version |
| `None` | `None` | connects with TLS 1.2 |
| `Tls12 \| Tls13` | `Tls12 \| Tls13` | connects with TLS 1.2 |
| `Tls12` | `Tls12` | connects with TLS 1.2 |

The same probe connected to an OpenSSL 3.5.9 `s_server` started with `-tls1_3` failed the same way, so this is not a peer-implementation problem: the platform TLS stack on this machine cannot complete a TLS 1.3 handshake at all. It is not a certificate problem, not a transport problem, and not a harness problem on our side.

A TLS 1.2 platform cell would not be a fair peer either: the managed stack does not speak TLS 1.2, so the two halves would not be running the same protocol. The platform TLS comparison therefore stays on Windows and linuxmini, and this machine contributes managed-only TLS numbers.

Medians below are the median of the three run medians.

| Cell | Managed median | Platform |
| --- | ---: | --- |
| Full handshake, loopback | 8.00 ms | not measured |
| Full handshake, in-memory | 7.70 ms | not measured |
| Resumed handshake, loopback | 0.833 ms | not measured |
| Resumed handshake, in-memory | 1.013 ms | not measured |
| 256 MiB, loopback, 16 KiB writes | 179.0 ms | not measured |
| 256 MiB, loopback, 64 KiB writes | 180.4 ms | not measured |
| 256 MiB, in-memory, 16 KiB writes | 150.8 ms | not measured |
| 256 MiB, in-memory, 64 KiB writes | 151.0 ms | not measured |
| 100-byte exchange, loopback | 88.46 µs | not measured |
| 1 KiB exchange, loopback | 89.21 µs | not measured |
| 100-byte exchange, in-memory | 23.09 µs | not measured |
| 1 KiB exchange, in-memory | 24.68 µs | not measured |

`run1` to `run3` agree on every managed row except the in-memory handshakes, where the resumed in-memory cell spans 0.719 to 1.156 ms and the full in-memory cell spans 7.63 to 9.03 ms. The managed side of this machine is stable elsewhere, but neither handshake row should be read as a tight number.
