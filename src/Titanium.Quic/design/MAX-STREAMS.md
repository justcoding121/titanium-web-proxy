# Stream concurrency credit

Date: 2026-12-05. Commits: `ac12d4542` (credit), `f644681fb` (regression). Release target 9.0.0.

## Defect

`QuicConnectionSession.Parameters` advertises `initial_max_streams_bidi` = 16 and `initial_max_streams_uni` = 16. `QuicFlow` copied those values into `_localMaxBidi`, `_localMaxUni`, `_peerMaxBidi`, and `_peerMaxUni` once, at connection setup, and never raised them. The `MAX_STREAMS` frame type (`0x12` bidirectional, `0x13` unidirectional) was defined, and no code constructed one, wrote one, or handled one on receive.

A managed HTTP/3 connection therefore died after exactly 16 requests. At concurrency 64 every measured run reported `ok = 768`, which is 48 connections times 16. At concurrency 1 the 16th request was followed by a 30 second client timeout with the UDP counters frozen. Phase 0b Step 2 failed 0 of 4 HTTP/3 rows on Windows and linuxmini, 10,181 errors, worst row `h3-h2c` at a 0.0026 request-rate ratio. The client's next `OpenOutboundStreamAsync` threw because the server's advertised limit never moved.

## Credit policy

The advertised cumulative limit for each stream type starts at the transport parameter and increases by one for each retired peer-initiated stream of that type, capped at 2^60 (`QuicFrames.MaxStreamsLimit`). A `MAX_STREAMS` frame is sent only when the new cumulative value is strictly greater than the last advertised value. The transport parameter counts as already advertised, so nothing is sent until a stream actually retires, and the sent value never decreases.

A peer-initiated stream is retired when both directions are terminal: the receive side is finished or reset, and the local send side has staged its final offset or a reset. A unidirectional peer stream has no local send side, so receive-done is enough. Locally initiated streams are not retired. They count against the peer's limit, and the peer is the endpoint that sends `MAX_STREAMS` for them.

This keeps the concurrent credit near the initial 16. Each stream the peer closes returns one slot, so a long-lived connection can open a new stream for every one that finishes, and the connection is not capped at 16 for its whole life. The first bidirectional frame is 17, then 18, and so on. The first unidirectional frame is 17.

It is fingerprint-neutral. `initial_max_streams_bidi` and `initial_max_streams_uni` stay 16. The handshake, the transport parameters, and every other wire-visible default are unchanged. The only new bytes are the `MAX_STREAMS` frames RFC 9000 section 4.6 requires after a stream closes.

## Receive rules

RFC 9000 sections 4.6 and 19.11. A limit above 2^60 is a frame encoding error, so the connection closes with `FRAME_ENCODING_ERROR` (0x07). A `MAX_STREAMS` that does not increase the limit is ignored. The specification requires that, because loss recovery retransmits frames and a later packet can carry an older limit. A decrease is not a connection error. `STREAM_LIMIT_ERROR` (0x04) remains the error for opening more streams than the peer has allowed. A later transport-parameter apply cannot lower a limit that a `MAX_STREAMS` frame has already raised.

## Where the frame is emitted

`GrantStreamCredit` still emits `MAX_DATA` and `MAX_STREAM_DATA`, and it also emits a pending `MAX_STREAMS` when one is waiting. Small HTTP/3 requests never extend the byte window, so retirement also emits on the stream-close path. When the final offset is staged alone, the `MAX_STREAMS` frame is appended to that same packet, so the peer applies the credit before it tries to open the next stream. When the final offset rides on the last data byte, or when the stream is reset, the frame goes out on the next packet. A receive that retires a stream emits at the end of that datagram.

## Tests

- `APeerMaxStreamsRaisesTheLocalOpenLimit`. A peer `MAX_STREAMS` raises the number of streams the local side may open, bidirectional and unidirectional.
- `AClosedStreamEmitsAHigherMaxStreams`. Closing peer streams emits `MAX_STREAMS`, the emitted value steps 17 then 18 and never decreases, and the handshake still decodes `initial_max_streams_bidi` and `initial_max_streams_uni` as 16.
- `AMaxStreamsAboveTheLimitIsRejectedAndALowerLimitIsIgnored`. A limit of `2^60 + 1` closes the connection with `FRAME_ENCODING_ERROR`. A lower limit and an equal limit are ignored, the connection stays open, and the previous limit is unchanged.
- `OneConnectionCarriesThirtyTwoSequentialRequests`. One managed loopback connection carries 32 sequential request and response streams. Before the fix the 17th `OpenOutboundStreamAsync` throws because the peer limit stays at 16.

## Matrix

`Titanium.Quic.Tests` with `TestCategory!=Slow&TestCategory!=Perf` is 268 tests after these four were added. `ManagedHttp3ProxyTests` has 6 tests, so each of the five consecutive runs is 6 of 6. The `Http3` filter is 191 tests. Loopback ephemeral ports only. No soak.

Windows, `TITANIUM_ALLOW_WILDCARD_BIND_TESTS=1` for the HTTP/3 runs:

- QUIC unit, offload unset: 268 of 268, 11 seconds.
- QUIC unit, `TITANIUM_UDP_OFFLOAD=0`: 268 of 268, 21 seconds.
- `ManagedHttp3ProxyTests`, five consecutive runs, offload 0: 6 of 6 each, in 39, 38, 38, 38, and 51 seconds.
- `Http3` filter, offload unset: 191 of 191, 2 minutes 41 seconds.
- `Http3` filter, offload 0: 191 of 191, 2 minutes 39 seconds.

linuxmini, separate worktree `~/work/twp-maxstreams` at `f644681fb`, governor `powersave`, `perf_event_paranoid` -1, shared checkout left untouched:

- QUIC unit, offload unset, load1 0.17: 268 of 268, 10 seconds.
- QUIC unit, offload 0, load1 0.46: 268 of 268, 9 seconds.
- `ManagedHttp3ProxyTests`, five consecutive runs, offload 0: 6 of 6 each. Load1 before the runs was 0.49, 2.55, 1.84, 1.04, and 1.12. Run 2 started at 2.55 because the previous run's build had not decayed, and it still passed.
- `Http3` filter, offload unset, load1 0.61: 191 of 191, 1 minute 15 seconds.
- `Http3` filter, offload 0, load1 0.80: 191 of 191, 1 minute 9 seconds.

macOS: not measured. Two checks about a minute apart read load1 7.22 and 6.22, with the 15 minute load near 5. A .NET 11 Kestrel repro was running at about 660 percent CPU (`/tmp/mac-nw-repro/kestrel`, listen and churn) together with MSBuild. Tests were not started on that host.
