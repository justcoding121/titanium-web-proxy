using System;
using System.Buffers;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Threading;

namespace Titanium.Tls;

/// <summary>
/// The record-layer state handed off from a <see cref="TlsStream"/>: the traffic protectors, the
/// transport, and any buffered ciphertext or plaintext tails. Disposing returns the buffers to
/// their pools, disposes the protectors, and closes the transport unless it was left open.
/// </summary>
internal sealed class TlsStreamDetach : IDisposable
{
    private byte[]? _ciphertextBuffer;
    private byte[]? _plaintextBuffer;
    private int _disposed;

    internal TlsStreamDetach(
        TlsTrafficKeys keys,
        Stream transport,
        bool leaveTransportOpen,
        byte[]? ciphertextBuffer,
        int ciphertextOffset,
        int ciphertextLength,
        byte[]? plaintextBuffer,
        int plaintextOffset,
        int plaintextLength,
        SslProtocols protocol,
        TlsCipherSuite cipherSuite)
    {
        Keys = keys;
        Transport = transport;
        LeaveTransportOpen = leaveTransportOpen;
        Protocol = protocol;
        CipherSuite = cipherSuite;
        _ciphertextBuffer = ciphertextBuffer;
        _plaintextBuffer = plaintextBuffer;
        CiphertextTail = ciphertextBuffer is null || ciphertextLength == 0
            ? ReadOnlyMemory<byte>.Empty
            : ciphertextBuffer.AsMemory(ciphertextOffset, ciphertextLength);
        PlaintextTail = plaintextBuffer is null || plaintextLength == 0
            ? ReadOnlyMemory<byte>.Empty
            : plaintextBuffer.AsMemory(plaintextOffset, plaintextLength);
    }

    internal TlsTrafficKeys Keys { get; }

    internal Stream Transport { get; }

    internal bool LeaveTransportOpen { get; }

    /// <summary>Unconsumed ciphertext bytes already read from the transport.</summary>
    internal ReadOnlyMemory<byte> CiphertextTail { get; }

    /// <summary>Decrypted plaintext bytes not yet returned to the caller.</summary>
    internal ReadOnlyMemory<byte> PlaintextTail { get; }

    internal SslProtocols Protocol { get; }

    internal TlsCipherSuite CipherSuite { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Keys.Read?.Dispose();
        Keys.Write?.Dispose();
        if (_ciphertextBuffer is not null)
        {
            InboundBufferPool.Return(_ciphertextBuffer);
            _ciphertextBuffer = null;
        }

        if (_plaintextBuffer is not null)
        {
            ArrayPool<byte>.Shared.Return(_plaintextBuffer, clearArray: true);
            _plaintextBuffer = null;
        }

        if (!LeaveTransportOpen)
        {
            Transport.Dispose();
        }
    }
}
