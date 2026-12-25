> For operators and library users. This page describes the managed TLS and QUIC stacks in this tree, and when the proxy uses them.

Titanium.Tls is a managed TLS 1.2 and TLS 1.3 implementation whose state machine is C#. Record protection, signatures, and the NIST curves use `System.Security.Cryptography`. X25519 is a managed ladder because it is not available through that API on every platform. Titanium.Quic is the QUIC library. The proxy uses both stacks by default. Set the flags false, or set `TITANIUM_MANAGED_STACK` to `0` or `false`, to keep authentication on `SslStream` and QUIC on the platform listener and connection types.

## Defaults

- A `ProxyServer` in the library leaves `UseManagedTlsStack` and `UseManagedQuicStack` true.
- `titanium run` leaves them true unless `--managed-stack=false`, `TITANIUM_MANAGED_STACK=0`, or `TITANIUM_MANAGED_STACK=false` says otherwise. The flag wins, then the variable, then the config file.
- The proxy and Gateway charts can still set `server.managedStack: false` to opt out.
- Inspector has a TLS stack switch in Advanced. It defaults to the managed stacks. Choosing the platform stacks sets both flags off before the proxy starts. FIPS mode, and `TITANIUM_MANAGED_STACK=0`, keep the platform stacks and show the reason.

Assigning either flag after `Start` throws. Reading the flags after `Start` is allowed.

## Turning it on

Precedence, highest first: `--managed-stack`, then `TITANIUM_MANAGED_STACK`, then the config file, then the product default. The environment variable accepts `1`, `true`, `0`, and `false`.

In config, `server.managedStack` sets both flags. `server.managedTls` and `server.managedQuic` override that umbrella. Omit all three and the library default stays in force.

In code, set the properties before `Start`:

```csharp
proxy.UseManagedTlsStack = true;
proxy.UseManagedQuicStack = true;
```

`new HttpClient(new TitaniumHttpHandler())` always uses the managed stacks. That handler has no flag. It is a separate package, `Titanium.Net.Http`. `samples/HttpClientManagedStack` sends one request as HTTP/1.1, one as HTTP/2, and one as HTTP/3. An application that does not run the proxy follows [Using the managed stack](Using-the-managed-stack).

## What needs the flag

Fingerprint evasion and terminating QUIC that arrives as raw datagrams need a stack this process owns. The platform TLS and QUIC APIs do not let a program choose the exact ClientHello, extension order, or QUIC Initial layout, and they do not expose raw UDP datagrams to a QUIC connection.

With the QUIC flag on, and when decryption is allowed:

- A QUIC datagram on a SOCKS5 UDP association is terminated by `ManagedQuicListener.CreateInjected`. The reply goes back to the client. A plain datagram to another destination stays on the relay. `DecryptSsl = false` keeps the whole association opaque.
- A QUIC datagram inside a CONNECT-UDP tunnel is terminated the same way when `DecryptSsl` is true and `BeforeTunnelConnectRequest` does not exclude or deny the target. Inner HTTP/3 requests run `BeforeRequest` / `BeforeResponse` and forward through `Http3OriginBridge`. A non-QUIC payload, or decryption left off, stays on the UDP socket and mints no certificate. Over HTTP/3, the tunnel uses QUIC DATAGRAM frames when both peers negotiate `max_datagram_frame_size` and `SETTINGS_H3_DATAGRAM` (`0x33`); otherwise it uses capsules on the request stream. See [MASQUE](MASQUE).
- A transparently redirected datagram is fed to the same injected listener (`TransparentQuicInject`). The accept loop is the full `Http3Connection` loop for the original destination, not handshake termination alone. The reply goes back to the caller. The listener does not open its own socket.

With the QUIC flag off, SOCKS5 UDP ASSOCIATE and CONNECT-UDP keep relaying. Transparent interception throws `ManagedStackRequiredException`. The message names `UseManagedQuicStack` and `TITANIUM_MANAGED_STACK`.

`clusters[].httpClient.fingerprint: chrome` asks for a browser ClientHello. The proxy reports an error when the managed TLS flag is off. While the bytes on the wire are still the engine's built-in hello, the handshake is refused instead of sending that hello.

An accepted connection on an injected listener runs `Http3Connection`. `TitaniumHttpHandler` speaks HTTP/3 on its own managed connection. Explicit and reverse HTTP/3 listeners can use this stack or the platform QUIC listener; see [HTTP/3](HTTP-3).

## Packet sealing

On Linux, AES-128-GCM packet sealing uses the system `libcrypto.so.3` when that library loads, reports OpenSSL 3 or later, exports the needed symbols, and passes a known-answer check. The library is not packaged. If any of those checks fail, sealing stays on the managed cipher and nothing throws at load time. Windows and macOS keep the managed cipher. Set `TITANIUM_OPENSSL_AESGCM` to `0`, `false`, `off`, or `no` to keep the managed cipher on Linux as well. Opening, AES-256-GCM, ChaCha20-Poly1305, header protection, and FIPS mode are unchanged. The ClientHello, the offered cipher list, and the transport parameters do not depend on whether this path is used.

## FIPS

`FipsEnvironment.IsEnabled` is true when Windows `FipsAlgorithmPolicy` is 1 or Linux `/proc/sys/crypto/fips_enabled` reads `1`. It is false on macOS. While that is true and neither `AllowManagedStackUnderFips` nor `TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1` is set, `ProxyServer.Start` turns both managed flags off and continues on the platform stacks. A config file that explicitly sets `managedStack`, `managedTls`, or `managedQuic` to true under FIPS without that override is still rejected by validation. `TlsStream` and `TitaniumHttpHandler` throw `NotSupportedException` unless `AllowManagedStackUnderFips` is set or that same variable is `1`. The override keeps the managed stacks and forces `TlsAlgorithmPolicy.FipsApprovedOnly`. This library is not a FIPS-validated module. Fingerprint fidelity is reduced under that policy.

## Fingerprint

`UseChromeFingerprintForManagedTls` sends the Chrome ClientHello bytes on the wire. `Titanium.Tls` completes TLS 1.3 and the modern ECDHE-AEAD TLS 1.2 suites on that hello, and falls back to `SslStream` only when a legacy origin picks a suite this stack does not implement. `TlsStream.FingerprintFidelity` is `Full`, `ReducedNoPostQuantum` when ML-KEM is unavailable, or `ReducedFipsPolicy` when the FIPS algorithm set is in force. `ReducedFipsPolicy` drops ChaCha20-Poly1305, X25519, and the hybrid share from the profile's offer.

## Limits

The managed client offers `TLS_AES_128_GCM_SHA256`, X25519 and P-256, and the signature schemes `ecdsa_secp256r1_sha256`, `ecdsa_secp384r1_sha384`, `rsa_pss_rsae_sha256`, and `rsa_pss_rsae_sha384`. Under `FipsApprovedOnly` the client share is P-256 and the group offer is P-256 and P-384. The server can also select AES-256-GCM, ChaCha20-Poly1305, P-384, and X25519MLKEM768 when the peer offers them. An RSA-2048 origin completes on that hello. TLS 1.2 and TLS 1.3 are offered. TLS 1.0 and TLS 1.1 are rejected. Stapled OCSP and SCT bytes are copied and not checked. Revocation follows `CertificateRevocationCheckMode` and defaults to `NoCheck`. Tickets resume only inside this stack.
