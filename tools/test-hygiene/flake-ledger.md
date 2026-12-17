# Flake ledger

A test that fails once and passes on retry is a **known-broken test**, not a green one. Before this
ledger existed, `tools/ci/Invoke-DotnetTestRetry.ps1` retried such tests, turned the job green, and
wrote `flaky-retried.json` — which nothing read. The result was that a flake could survive for releases
at a time, and the first anyone noticed was a red `merge-gate` on a release pull request, at the worst
possible moment.

`flaky-retried.json` is still written; `tools/test-hygiene/Assert-FlakeLedger.ps1` now reads it on every
run and **fails the check** unless the test is listed here with an owner and an expiry date.

## Rules

1. A flake is debt with an owner and a due date. Add it here only to unblock a merge that is otherwise
   sound; fixing it is the preferred option and is what the release work in `8.0.11` did.
2. `expires` is a date. After it, the guard fails the build and tells you to fix the test. Extending an
   expiry is a deliberate, visible act — not a silent retry.
3. `root_cause` is mandatory. "Flaky" is not a root cause. Say what raced: which signal the test polled,
   which it asserted on, which timeout it depended on, or which shared resource it reused.
4. When the test is fixed, remove the entry in the same change. `Assert-FlakeLedger.ps1` reports stale
   entries (listed here but no longer flaking) as warnings so this list cannot quietly rot.

## What the guard does *not* do

It cannot prove a test is deterministic; it only guarantees that a test observed flaking is never
silently retried to green. Determinism at the source is `Titanium.TestKit.Shared.Wait`'s job: wait on
everything the asserts need, not on a proxy signal, and fail with the observed state.

## Entries

Each entry is a row in the table below. Keep it sorted by test name.

| test | owner | expires | root_cause |
| --- | --- | --- | --- |
| `Titanium.Web.Proxy.UnitTests.H1FlatWireRelayTests.Transparent_WebSocketUpgrade_RelaysThe101AndBothDirectionsRaw` | justcoding121 | 2027-01-16 | Session-path 101 tunnel teardown race: after the client disposes, TcpHelper.SendRawNoTap cancels the origin->client copy and disposes the origin connection; the origin's pending ReadAsync can miss the FIN within the test's fixed 5s WaitAsync (H1FlatWireRelayTests.cs:2077), so originTask never observes EOF. Pre-existing on develop (#1376); not touched by PR #1407. |
