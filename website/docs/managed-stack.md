# Managed stack without the proxy

> For an application that wants this TLS and QUIC stack and does not run Titanium Web Proxy.

The libraries are prepared in this repository as `0.1.0-preview.1`. They are not published. `tools/managed-stack/pack-and-build-samples.ps1` packs them into `artifacts/managed-feed` and builds the samples from that feed.

## Packages

- `Titanium.Net.Http` is the package an application references for `HttpClient`. `TitaniumHttpHandler` always uses the managed stacks. It has no flag.
- `Titanium.Tls` offers TLS 1.2 and TLS 1.3. `Titanium.Quic` is QUIC v1.
- `Titanium.Http3` is framing and QPACK. It does not open a socket.
- `Titanium.Net.Compatibility` copies platform QUIC options onto the managed types. `Titanium.Net.Http` does not reference it.
- `Titanium.Quic` also depends on `Titanium.Quic.UdpOffload`.

## Samples

`samples/HttpClientManagedStack` sends one HTTPS request as HTTP/1.1, one as HTTP/2, and one as HTTP/3. HTTPS HTTP/2 from this handler sends `:scheme https`. A server that rejects the request with 400 or 421 is retried once over HTTP/1.1 when the request allows a lower version.

`samples/TlsStreamEcho` authenticates a loopback client and server and echoes two bytes. `samples/QuicEcho` does the same on one QUIC stream. Both listen on `127.0.0.1` with an ephemeral port.

## Packet sealing

On Linux, `Titanium.Quic` seals AES-128-GCM packets with the system `libcrypto.so.3` when that library is present and usable. The library is not packaged. A missing, old, or failing library falls back to the managed cipher. Windows and macOS keep the managed cipher. `TITANIUM_OPENSSL_AESGCM=0` turns the system library off.

## FIPS

These libraries are not a FIPS-validated module. While FIPS mode is on, `TlsStream` and `TitaniumHttpHandler` throw unless `AllowManagedStackUnderFips` is set or `TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1`.
