The managed stack is a TLS 1.3 and QUIC v1 implementation that TWP and a standalone `HttpClient` can opt into. Crypto and protocol logic are synchronous and do not perform I/O. `TlsStream` and, later, the QUIC drivers are the only places that wait.

## Names

Public names follow the protocol and mirror the BCL type they stand in for. `TlsStream` stands in for `SslStream`. QUIC types keep a `Managed` prefix (`ManagedQuicConnection`, `ManagedQuicListener`, `ManagedQuicStream`) because `System.Net.Quic` already exports the plain names and TWP imports that namespace. A guard test fails if a public simple name collides with `System.Net.Security`, `System.Net.Quic`, `System.Net.Sockets`, or `System.Security.Authentication`.

`SslClientHelloInfo` has a public constructor, so the managed stack can construct it. The QUIC listener callback cannot, because it takes a sealed `QuicConnection`. That callback is `ManagedQuicConnectionOptionsCallback`.

## Ownership

Handshake messages and extensions are span codecs. A known extension on the wrong message is `illegal_parameter`, an unknown extension is retained, and a duplicate of either is `illegal_parameter`. `TlsEngine` owns the role and the handshake state. The client owns one `TlsKeySchedule`, one `TranscriptStore`, and a read and a write record protector. It is sans-IO: `Advance` takes bytes and returns bytes to send plus events. Events that need the caller (`ClientHelloReceived`, `ServerCertificateReceived`) pause the engine. The caller does the async work and then calls `Resume`. The client checks ServerHello, HelloRetryRequest, the certificate chain and hostname, CertificateVerify, and Finished, then installs application keys. A stapled OCSP response is copied onto the certificate check and is not passed to `X509Chain`, which cannot consume one. The server pauses on ClientHello. The callback supplies the certificate and the selection, and Resume writes the flight. No cryptographic method returns a `Task` or `ValueTask`.

`TlsStream` owns the inner `Stream`, the pooled receive buffer, and the engine. Read and write run on the caller's continuation. There is no pipe, no channel, and no extra thread per connection.

Secrets live in `SecretBuffer` (pinned, zeroed on dispose). A stage transition in `TlsKeySchedule` zeroes the secret it consumes. Short-lived key material uses `stackalloc` and `CryptographicOperations.ZeroMemory`. Secrets are not stored in strings, lists, or async state machines.

## Threading

The engine is not thread-safe. `TlsStream` will serialize reads with one lock and writes with another, matching a full-duplex `SslStream`. Crypto runs on the caller. `CryptoExecutionPolicy` marks online revocation and a non-software private key for offload. The engine does not hop threads; certificate validation performs that hop.

## Fingerprints

A profile is data. `TlsFingerprintProfile` is the public abstract type. `ChromeFingerprintProfile` is the only profile this plan ships, and it is a thin subclass over an internal template. `ClientHelloTemplate` stays internal until a second browser lands. No code outside `Fingerprint/Profiles/Chrome*.cs` may mention Chrome. Adding another browser later is a template, captures, and tests. A template entry is either implemented or advertised-only. The engine aborts if a server selects an advertised-only item.

Chrome 158 captures (see `SPIKES.md`) fix the cipher list, the group list, a 32-byte session id, GREASE in the first and last extension slots, and an X25519MLKEM768 key share whose X25519 half is independent of the separate X25519 share. Extension slots between the GREASE values permute. Fresh profiles have no padding and no `pre_shared_key`.

## Record and transcript decisions already in the code

`TlsHkdf.ExpandLabel` uses one HMAC when the output fits in one hash block, and `HKDF.Expand` otherwise. `HKDF.Expand` allocates about 288 bytes on this PC; the HMAC path allocates nothing in Release.

`TranscriptStore` still rehashes the whole buffer. The next change replaces that with `IncrementalHash` and drops raw bytes once HelloRetryRequest is no longer possible and binders are done.

`TlsRecordProtector` throws on a bad record today. The engine-facing API will return a status and an alert. Only `TlsStream` turns a fatal status into an exception, so a peer that sends garbage cannot force an exception per record.

## Key exchange

X25519 is a managed 51-bit-limb ladder. Each product column is one widening multiply after the 2^255 terms are reduced by 19, which is the radix-2^51 schedule for the RFC 7748 prime (2^255 ≡ 19). Inversion uses the fixed chain for z^(2^255 - 21): z^2, z^9, z^11, then the blocks 2^5-1 through 2^250-1, finishing with five squares and a multiply by z^11 (254 squares and 11 multiplies, no branch on the exponent). Windows can do `curve25519` through `ECDiffieHellman`; macOS and Linux cannot (`PlatformNotSupportedException` in S1). The managed ladder stays the portable implementation. `IKeyExchangeGroup` can call the platform later where it exists. X25519MLKEM768 is the ML-KEM-768 encapsulation key or ciphertext followed by a fresh X25519 public key, and the shared secret is the ML-KEM secret followed by the X25519 secret. ML-KEM and SHA-3 are present on Windows and Linux and absent on macOS. `MlKem768.Create` uses the platform when `MLKem.IsSupported` is true and `ManagedMlKem768` otherwise. The managed path always hashes with `ManagedKeccak`, so it does not depend on platform SHA-3. Field reduction is a Barrett multiply-shift (floor(2^32 / q) = 1290167) plus one arithmetic correction, compression uses floor(n / (2q)) as a multiply by ceil(2^40 / (2q)), and a 12-bit coefficient loses one q with a mask rather than a division. Decapsulation compares the re-encrypted ciphertext with `CryptographicOperations.FixedTimeEquals` and selects K or K-bar = J(z || c) with an all-ones mask, so a bad ciphertext does not take a branch. `SampleNTT` still rejects samples in a loop, and that loop reads only the public matrix seed. The default ClientHello offers x25519 (`0x001D`) and secp256r1 (`0x0017`) and one X25519 key share. X25519MLKEM768 is used when the peer offered it, including a Chrome profile at full fidelity, and `FipsApprovedOnly` still drops it. Ed25519 verification reuses this field and platform SHA-512. It is verify-only, scheme `0x0807`, and `TlsAlgorithmPolicy.FipsApprovedOnly` rejects it. The Chrome profile does not advertise it.

## What is not decided here

QUIC packet layout, loss recovery, and the HTTP/3 client are specified when their phase starts. The Phase 2 kickoff writes that spec and shows it to the user before implementation.
