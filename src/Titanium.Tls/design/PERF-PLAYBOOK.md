Parity work for the managed TLS and QUIC stacks. A direct fix is a cause already identified in the code. A playbook entry is a hypothesis: record it before the change, re-measure, then keep or revert.

The unit and full-test jobs exclude `TestCategory=Perf` until the managed-stack workflow runs that category. Run the guards with `--filter TestCategory=Perf`.

## Direct (certain)

Before numbers are the measurements already on record. After is filled when the fix is re-measured (3 runs, median).

| Id | Cause | Cell before | After |
| --- | --- | --- | --- |
| D1 | X25519 field arithmetic: three `BigMul` calls per scaled product, bit-emulated carries, and an inversion that multiplies on almost every exponent bit | 767 µs per scalar multiplication. Windows full handshake 0.75, in-memory 0.69. linuxmini QUIC handshake 0.355 | pending |
| D2 | Eager handshake buffers on the large object heap, kept for the life of the connection | Windows idle 961 KB per connection against 84 KB platform. The guard on this PC measured 866151 managed bytes against 20896 platform bytes, and 664 bytes allocated per 1 KiB record after warmup | pending |
| D3 | Stream bytes stored one byte at a time, and every STREAM frame copies every byte the connection has already received | linuxmini QUIC 64 KiB bulk 0.012, about 136 MiB allocated per 64 KiB. The guard on this PC allocated 10960522584 bytes in the first 50 echoes of 64 KiB and 75918811144 bytes in the last 50, on one connection | pending |
| D4 | Per-datagram clear of a 64 KiB buffer, a fresh array per datagram, a linked cancellation source per receive, and a 1 ms delay when a timer is due | Folded into the QUIC small (0.306) and bulk cells | pending |

## Playbook entries

Each entry, when it is tried, has:

- an id (`PT1`, `PQ1`, ...)
- the cell and its current ratio
- the hypothesis and the evidence for it
- the exact change, with commit sha
- the re-measurement (3 runs, median, confidence interval)
- **Keep** or **Revert**, with the reason

No entry has been tried yet. D1 through D4 come first.
