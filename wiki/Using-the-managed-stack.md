> For an application that references the packages and does not run the proxy.

The packages are prepared in this tree and are not published. `tools/managed-stack/pack-and-build-samples.ps1` packs them into `artifacts/managed-feed` and builds the samples from that feed.

## HTTP

`Titanium.Net.Http` is the package an application references when it wants `HttpClient` on this stack. The handler always uses the managed TLS and QUIC stacks. It has no flag.

```csharp
using var handler = new TitaniumHttpHandler();
using var client = new HttpClient(handler);
using var response = await client.GetAsync("https://example.com/");
```

`samples/HttpClientManagedStack` sends one HTTPS request as HTTP/1.1, one as HTTP/2, and one as HTTP/3. HTTPS HTTP/2 from this handler sends `:scheme https`. A server that rejects the request with 400 or 421 is retried once over HTTP/1.1 when the request allows a lower version.

## TLS and QUIC

`samples/TlsStreamEcho` authenticates a loopback `TlsStream` pair and echoes two bytes. `samples/QuicEcho` does the same on one `ManagedQuicConnection` stream. Both listen on `127.0.0.1` with an ephemeral port.

`Titanium.Http3` is the framing and QPACK library. It does not open a socket. `Titanium.Net.Compatibility` copies platform QUIC options onto the managed types. `Titanium.Net.Http` does not reference that compatibility package.

## FIPS

These libraries are not a FIPS-validated module. While FIPS mode is on, `TlsStream` and `TitaniumHttpHandler` throw unless `AllowManagedStackUnderFips` is set or `TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1`.
