> For operators who need a UDP relay, and for .NET library users using CONNECT-UDP.

CONNECT-UDP (RFC 9298) is how a client sends one UDP flow through an HTTP proxy. The proxy opens a connected UDP socket to the target and copies datagrams both ways. A QUIC payload inside that flow is terminated only when the managed QUIC stack is on and decryption is allowed. Otherwise the datagrams stay opaque and no certificate is minted.

## Listeners

The dedicated listener type is `masque`. It is a TLS endpoint that speaks HTTP/2 (`h2`) and advertises extended CONNECT. The request is:

```http
:method CONNECT
:protocol connect-udp
:scheme https
:path /.well-known/masque/udp/{host}/{port}/
capsule-protocol: ?1
```

On that HTTP/2 stream, datagrams travel in RFC 9297 capsules. Context ID 0 is the UDP payload. Any other context is ignored. Unknown capsule types are skipped. A declared length above 2048 bytes is discarded as it arrives and is never buffered.

The same request is accepted on other listeners when `acceptConnectUdp` is true, including an HTTP/3 listener. That flag does not follow from WebSocket or WebTransport settings.

HTTP/1.1 Upgrade (RFC 9298 section 3.3) stays off unless `allowHttp11Upgrade` is true. With the flag on, the handshake offers `h2` and `http/1.1`. A client sends `GET` on the same path with `Connection: Upgrade`, `Upgrade: connect-udp`, and `Capsule-Protocol: ?1`. The listener answers `101 Switching Protocols` and then reads capsules on that connection until the tunnel ends, then closes it. With the flag off, the handshake offers only `h2`.

## Tunneled QUIC

With `UseManagedQuicStack = true` and `DecryptSsl = true`, and when the target is not excluded and `BeforeTunnelConnectRequest` does not clear decryption or deny the tunnel, a QUIC payload is terminated with `ManagedQuicListener.CreateInjected`. The injected listener runs the HTTP/3 accept loop. Inner requests fire `BeforeRequest` and `BeforeResponse` and are forwarded with `Http3OriginBridge`.

When `DecryptSsl = false`, the host is excluded, `BeforeTunnelConnectRequest` turns decryption off, or the payload is not QUIC, the relay stays opaque UDP. No certificate is minted for that flow. There is no separate `decryptTunneledHttp3` switch: decryption follows `DecryptSsl` and the connect event.

On a `type: masque` listener the client still speaks HTTP/2 (or HTTP/1.1 when `allowHttp11Upgrade` is true). Termination applies to the QUIC inside the tunnel, not to an HTTP/3 hop between the client and this listener. SOCKS5 UDP ASSOCIATE uses the same injected terminator when the managed stack and decryption are on.

## HTTP/3 datagrams

On an HTTP/3 CONNECT-UDP stream, when both peers negotiate RFC 9221 `max_datagram_frame_size` and RFC 9297 `SETTINGS_H3_DATAGRAM` (`0x33`), UDP rides QUIC DATAGRAM frames. Each datagram is a QUIC variable-length quarter stream ID, context ID 0, then the UDP payload. That path avoids head-of-line blocking on the request stream. If either peer does not negotiate those settings, the tunnel falls back to RFC 9297 capsules on the request stream. Capsules on a reliable stream still block behind a large body.

## What this listener does not do

The dedicated `masque` listener does not speak HTTP/3 to the client and does not advertise Alt-Svc. It does not implement CONNECT-IP. WebTransport is a separate listener. Without `acceptConnectUdp`, other listener types reject `connect-udp` with 501. Server-wide `BlockPrivateNetworkDestinations` and `BlockLoopbackDestinations` also apply: when every resolved address is blocked, CONNECT-UDP answers `403`.

Client support for CONNECT-UDP is covered by tests and remains experimental (`TWP001`).

## Safe defaults

Authentication is required unless `requireAuth` is false. Put users in `listeners[].masque.credentials`. Each entry has a `username` and a `passwordEnv`, the name of an environment variable that holds the password. The password is never written in the config file. The listener hashes it with SHA-256 and compares in constant time. A missing or empty variable fails startup. With no credentials and `requireAuth` left on, validation fails with "masque listener requires credentials or requireAuth: false". Library users can set `MasqueOptions.AuthenticateFunc` instead; if that is null the listener falls back to `ProxyServer.ProxyBasicAuthenticateFunc`, and if both are null it answers 407. Turning authentication off on a non-loopback address produces a configuration warning.

Allowed target ports default to 443. The tunnel pins one address at open time, and that address is blocked when it is loopback, private, link-local, site-local, multicast, `::`, a documentation or benchmark range (`192.0.0.0/24`, `192.0.2.0/24`, `198.18.0.0/15`, `198.51.100.0/24`, `203.0.113.0/24`), or an IPv6 form that embeds one of those (`::ffff:0:0/96`, NAT64 `64:ff9b::/96`, 6to4 `2002::/16`, Teredo `2001::/32`). A later DNS change cannot move the socket. Relax either control explicitly in configuration. This policy fails closed.

Caps default to 16 tunnels per client address and 1024 per listener. Each tunnel also has a one-second token bucket (1000 datagrams and 1,000,000 bytes). The idle timer defaults to 120 seconds and resets on traffic in either direction. A full client-bound queue drops datagrams. UDP send failures are counted and do not close the tunnel.

```yaml twp
listeners:
  - type: masque
    host: 0.0.0.0
    port: 443
    masque:
      requireAuth: true
      credentials:
        - username: relay
          passwordEnv: MASQUE_RELAY_PASSWORD
      allowedPorts: [443]
      blockPrivateTargets: true
      maxTunnels: 1024
      maxTunnelsPerClient: 16
      idleTimeoutSeconds: 120
      maxDatagramsPerSecond: 1000
      maxBytesPerSecond: 1000000
```

In code, add a `MasqueProxyEndPoint` and set `GenericCertificate` to a certificate clients trust. When the certificate is left unset, the listener generates a leaf for `localhost` from the proxy certificate manager. `DecryptSsl` defaults to true on this listener, so tunneled QUIC is terminated when `UseManagedQuicStack` is on.
