# Titanium.Net.Http

`HttpMessageHandler` for HTTPS on the managed TLS stack. `SslProtocols.None` offers TLS 1.3 and modern AEAD TLS 1.2. HTTP/1.1 and HTTP/2 use TCP. HTTP/3 uses QUIC.

```csharp
using var client = new HttpClient(new TitaniumHttpHandler
{
    FingerprintProfile = TlsFingerprintProfiles.Chrome,
});
using HttpResponseMessage response = await client.GetAsync("https://example.com/");
```

Choose a version on the request. `RequestVersionExact` keeps that version. `RequestVersionOrLower` may fall back.

```csharp
request.Version = HttpVersion.Version30;
request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
```

While FIPS mode is on, `SendAsync` throws unless `AllowManagedStackUnderFips` is set or `TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1`. The package is not a FIPS-validated module.

## Limits

- TLS 1.0 and TLS 1.1 are rejected.
- HTTPS HTTP/2 is sent with `:scheme https` over the managed TLS stream. A replay-safe 400 or 421 is retried once as HTTP/1.1 when a lower version is allowed.
- Exact HTTP/3 through an HTTP proxy fails. Any other version policy uses the proxied TCP path.
- `AutomaticDecompression` decodes gzip, deflate, and brotli on HTTP/1.1, HTTP/2, and HTTP/3.
- HTTP/3 has no server push, no 0-RTT, and no extended CONNECT.

`samples/HttpClientManagedStack` sends HTTP/1.1, HTTP/2, and HTTP/3. HTTP/1.1 must succeed for a zero exit code.

```
dotnet run --project samples/HttpClientManagedStack -- https://example.com/
```
