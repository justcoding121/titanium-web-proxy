# Titanium.Http3

HTTP/3 framing for .NET. This package holds the pieces that do not know about a proxy or a socket: variable-length integers, frame types, stream types, error codes, the frame layout, the capsule reader, SETTINGS, Huffman coding, and the QPACK tables, encoder, and decoder.

```csharp
Span<byte> buffer = stackalloc byte[8];
int written = Http3VarInt.Write(buffer, 1500);
Http3VarInt.TryRead(buffer[..written], out ulong value, out int consumed);
```

## Limits

The codec does not open a socket and does not perform a handshake. The proxy still reads frames and writes them to a stream, including the platform QUIC finish bit.

This package is experimental. It is not a FIPS-validated module.
