Parity work for the managed TLS and QUIC stacks. A direct fix is a cause already identified in the code. A playbook entry is a hypothesis: record it before the change, re-measure, then keep or revert.

The unit and full-test jobs exclude `TestCategory=Perf` until the managed-stack workflow runs that category. Run the guards with `--filter TestCategory=Perf`.

## Direct (certain)

Before numbers are the measurements already on record. After is filled when the fix is re-measured (3 runs, median).

| Id | Cause | Cell before | After |
| --- | --- | --- | --- |
| D1 | X25519 field arithmetic: three `BigMul` calls per scaled product, bit-emulated carries, and an inversion that multiplies on almost every exponent bit | 767 µs per scalar multiplication. Windows full handshake 0.75, in-memory 0.69. linuxmini QUIC handshake 0.355 | This PC, tiering off, 200 calls: 216, 221, 262 µs, median 221 µs. The 60 µs gate is still missed. RFC 7748, Wycheproof, Ed25519, a BigInteger ladder, and max-bound limbs passed |
| D2 | Eager handshake buffers on the large object heap, kept for the life of the connection | Windows idle 961 KB per connection against 84 KB platform. The guard on this PC measured 866151 managed bytes against 20896 platform bytes, and 664 bytes allocated per 1 KiB record after warmup | Handshake buffers are exact-size arrays, released once the handshake is idle, and kept again after the first application record. Steady-state sync records allocate 0 bytes across 1000 records. The idle gap was not in the engine. A walk of the 200 held streams found about 4 KB of managed state per stream, but each socket keeps a reference to the buffer its last read used (the cached receive event args), so the 16645-byte receive buffer stayed reachable after the stream dropped it: 33 KB per connection pair. Receive buffers now come from an exact-size shared pool, so that reference points at a shared buffer. The handshake output, the ClientHello flight writers and the join writer are reused and pooled, the handshake secrets, key shares, key schedule and transcript hash are disposed once connected, and the pump no longer copies each flight with ToArray. One handshake now allocates 181400 bytes (was 220456) and does not reach the large object heap; the budget is 199540. Steady-state sync records still allocate 0 bytes across 1000 records. Idle on this PC is 9834 managed bytes against about 20900 platform bytes (was 43212). Windows loopback and in-memory handshakes (3 BenchmarkDotNet runs, median of medians, platform over managed): full 3.653 ms over 3.185 ms = 1.15 and 2.535 ms over 2.205 ms = 1.15; resumed 3.585 ms over 1.614 ms = 2.22 and 2.511 ms over 1.074 ms = 2.34. The idle gate passes |
| D3 | Stream bytes stored one byte at a time, and every STREAM frame copies every byte the connection has already received | linuxmini QUIC 64 KiB bulk 0.012, about 136 MiB allocated per 64 KiB. The guard on this PC allocated 10960522584 bytes in the first 50 echoes of 64 KiB and 75918811144 bytes in the last 50, on one connection | Stream payload lives in pooled 16 KiB blocks. `QuicSendBuffer` copies each write in with `Span.CopyTo`, credits bytes against the peer's limits with a cursor instead of moving them between lists, hands frames a view over the block instead of `ToArray()`, and rewinds the cursor when a packet is refused instead of `InsertRange`. Blocks return to `ArrayPool` once every byte in them has been framed. `QuicReceiveRing` replaces the unbounded `List<byte> Delivered` and is bounded by the receive window because `TryExtendReadWindow` releases the blocks the application read, so memory is O(window) rather than O(bytes transferred). `QuicReassembly` writes in-order bytes straight into the sink with no `data.ToArray()`, holds out-of-order pieces in rented buffers, and `PushCrypto` appends into a pooled writer the TLS engine reads without copying. The two `QuicAckRange[32]` arrays each datagram allocated became per-connection scratches. Steady state on this PC is 6168 bytes per 64 KiB echo through the flow layer, under the 8192 target. Over loopback the whole connection allocates 839230 bytes per 64 KiB echo (3 runs: 840082, 834839, 839230), flat rather than growing, against 10960522584 in the first group and 75918811144 in the last before; the rest is the per-datagram work D4 owns. The quadratic guard passes 3 of 3. linuxmini 3 runs, medians of medians, platform over managed: bulk 64 KiB 134.6 µs over 2231.1 µs = 0.060 (was 0.012), small 41.15 µs over 118.49 µs = 0.347 (was 0.306). The platform half of both cells needs `LD_LIBRARY_PATH` to point at a `libmsquic` build |
| D4 | Per-datagram clear of a 64 KiB buffer, a fresh array per datagram, a linked cancellation source per receive, and a 1 ms delay when a timer is due | Folded into the QUIC small (0.306) and bulk cells | Three attempts were reverted because the UDP bulk echo then read zero bytes: returning ciphertext buffers without clearing, sealing long-header plaintext with stackalloc, and flushing a read only when the receive window moves. The read flush also drains staged frames |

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

### Constant-time evidence

C2 (`ScalarMultTimingDoesNotSeparateFixedFromRandom`, 100,000 samples) passed on the D1 ladder. The absolute Welch t stayed at or below 10, which is the test's bound.
