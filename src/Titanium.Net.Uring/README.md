# Titanium.Net.Uring

A Linux io_uring socket engine for the Titanium proxy data path. This project is the only place that calls `io_uring_setup`, `io_uring_enter` and `io_uring_register`. The engine owns a small number of rings, each driven by one loop thread: multishot accept on the listening socket, a registered send slab, a kernel-provided receive buffer ring, and one submit and one wait per loop turn for everything staged by every connection on that ring.

It is an experiment. It is off unless `TITANIUM_URING=1` is set, `TITANIUM_URING=0` forces it off, and it is used only on Linux after a startup probe has created a ring, pinned the registered buffer and moved bytes across a loopback pair. Any failure leaves the portable socket path in place. The measured result is in `src/Titanium.Tls/design/PERF-PLAYBOOK.md` under "Reverse data-path parity, Part E".

This package is experimental. It is not a FIPS-validated module.
