using System;

namespace Titanium.Tls;

/// <summary>Supplies buffered handshake ciphertext to a non-blocking <see cref="TlsStream" /> handshake.</summary>
internal interface ITlsHandshakeReadSource
{
    /// <summary>Takes available handshake bytes without blocking; false when no bytes are ready yet.</summary>
    bool TryReadHandshakeInput(Span<byte> destination, out int count);
}
