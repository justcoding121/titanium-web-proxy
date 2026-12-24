# Titanium.Quic

Managed QUIC v1 for .NET, built on Titanium.Tls. The package also depends on Titanium.Quic.UdpOffload for the socket batch path.

The proxy calls this stack when `UseManagedQuicStack` is on. The library default is on. Set the flag false, or set `TITANIUM_MANAGED_STACK` to `0` or `false`, to keep the platform path. SOCKS5 UDP ASSOCIATE, CONNECT-UDP, and transparent interception then hand a QUIC datagram to a listener that does not open its own socket. A plain datagram stays on the relay. With the flag off, the relay stays on the platform path, and transparent interception throws.

```csharp
await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
{
    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
    AllowManagedStackUnderFips = true,
    ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
    {
        ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
    }),
});
```

## Limits

The client Initial offers `TLS_AES_128_GCM_SHA256`. HTTP/3 framing on an accepted proxy connection still uses the platform stream. 0-RTT stays off unless the caller turns it on. The first client Initial is padded to 1200 bytes. On Linux, AES-128-GCM sealing uses the system `libcrypto.so.3` when it is usable; otherwise the managed cipher runs. Set `TITANIUM_OPENSSL_AESGCM=0` to keep the managed cipher.

This package is experimental. It is not a FIPS-validated module. While FIPS mode is on, a connection throws unless `AllowManagedStackUnderFips` is set or `TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1`.

`samples/QuicEcho` connects on loopback and echoes two bytes on one stream.
