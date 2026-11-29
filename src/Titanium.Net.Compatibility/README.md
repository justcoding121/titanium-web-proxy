# Titanium.Net.Compatibility

Adapters that copy `QuicClientConnectionOptions` and `QuicListenerOptions` onto the managed QUIC option types. The proxy calls them when `UseManagedQuicStack` is on. The library default is off.

A setting the managed client cannot apply is listed by `UnsupportedSettings` and is not copied.

```csharp
ManagedQuicClientConnectionOptions managed = QuicClientOptionsAdapter.ToManaged(platformOptions);
IReadOnlyList<string> refused = QuicClientOptionsAdapter.UnsupportedSettings(platformOptions);
```

## Limits

This package does not open a connection. `Titanium.Net.Http` does not reference it. A host name, a connection close code, a receive window, a stream-capacity callback, and listener application protocols stay refused.

This package is experimental. It is not a FIPS-validated module.
