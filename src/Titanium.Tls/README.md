# Titanium.Tls

Managed TLS 1.2 and TLS 1.3 for .NET. The protocol state machine is C#. Record protection, signatures, and the NIST curves use `System.Security.Cryptography`. X25519 is a managed ladder.

The proxy calls this stack when `UseManagedTlsStack` is on. The library default is on. Set the flag false, or set `TITANIUM_MANAGED_STACK` to `0` or `false`, to keep `SslStream`.

```csharp
var options = new TlsStreamOptions { AllowManagedStackUnderFips = true };
await using var stream = new TlsStream(tcp, options);
await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
{
    TargetHost = "localhost",
    EnabledSslProtocols = SslProtocols.Tls13,
    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
});
await stream.WriteAsync(payload);
```

## Limits

The client hello offers `TLS_AES_128_GCM_SHA256`. A fingerprint profile is stored and reported. It is not the hello on the wire. TLS 1.2 and TLS 1.3 are offered. TLS 1.0 and TLS 1.1 are rejected. Online revocation stays `NoCheck`. Stapled OCSP and certificate timestamps are copied and not checked. Post-handshake client authentication is not implemented.

This package is experimental. It is not a FIPS-validated module. While FIPS mode is on, authentication throws unless `AllowManagedStackUnderFips` is set or `TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1`.

`samples/TlsStreamEcho` opens a loopback client and server and echoes two bytes.
