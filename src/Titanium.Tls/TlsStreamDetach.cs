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
    private bool _ownsCiphertextBuffer;
    private readonly bool _ownsPlaintextBuffer;
    private int _disposed;
    private int _keysTaken;
    private int _transportReleased;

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
        TlsCipherSuite cipherSuite,
        bool ownsCiphertextBuffer = true,
        bool ownsPlaintextBuffer = true)
    {
        Keys = keys;
        Transport = transport;
        LeaveTransportOpen = leaveTransportOpen;
        Protocol = protocol;
        CipherSuite = cipherSuite;
        _ciphertextBuffer = ciphertextBuffer;
        _plaintextBuffer = plaintextBuffer;
        _ownsCiphertextBuffer = ownsCiphertextBuffer;
        _ownsPlaintextBuffer = ownsPlaintextBuffer;
        CiphertextTail = ciphertextBuffer is null || ciphertextLength == 0
            ? ReadOnlyMemory<byte>.Empty
            : ciphertextBuffer.AsMemory(ciphertextOffset, ciphertextLength);
        PlaintextTail = plaintextBuffer is null || plaintextLength == 0
            ? ReadOnlyMemory<byte>.Empty
            : plaintextBuffer.AsMemory(plaintextOffset, plaintextLength);
    }

    internal TlsTrafficKeys Keys { get; }

    internal Stream Transport { get; private set; }

    /// <summary>
    ///     Replaces the transport after a handoff was declined and the original transport was already
    ///     released. The caller owns the replacement and the detach disposes it as usual.
    /// </summary>
    internal void ReplaceTransport(Stream transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        Transport = transport;
    }

    internal bool LeaveTransportOpen { get; }

    /// <summary>Unconsumed ciphertext bytes already read from the transport.</summary>
    internal ReadOnlyMemory<byte> CiphertextTail { get; private set; }

    /// <summary>
    ///     Prepends bytes to the transport stream by appending them after the existing ciphertext tail.
    ///     Used when a handoff is declined after the transport already read ahead: the drained bytes arrived
    ///     after the tail and must be decrypted in that order.
    /// </summary>
    internal void PrependCiphertext(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        ReadOnlySpan<byte> tail = CiphertextTail.Span;
        var combined = new byte[tail.Length + bytes.Length];
        tail.CopyTo(combined);
        bytes.CopyTo(combined.AsSpan(tail.Length));
        if (_ciphertextBuffer is not null && _ownsCiphertextBuffer)
        {
            InboundBufferPool.Return(_ciphertextBuffer);
        }

        _ciphertextBuffer = combined;
        _ownsCiphertextBuffer = true;
        CiphertextTail = combined.AsMemory(0, combined.Length);
    }

    /// <summary>Decrypted plaintext bytes not yet returned to the caller.</summary>
    internal ReadOnlyMemory<byte> PlaintextTail { get; }

    internal SslProtocols Protocol { get; }

    internal TlsCipherSuite CipherSuite { get; }

    /// <summary>
    ///     Transfers ownership of the traffic protectors to the caller. After this the detach's
    ///     <see cref="Dispose" /> no longer disposes them.
    /// </summary>
    internal TlsTrafficKeys TakeKeys()
    {
        if (Interlocked.Exchange(ref _keysTaken, 1) != 0)
        {
            return default;
        }

        return Keys;
    }

    /// <summary>
    ///     Leaves the transport open on dispose, for a caller that owns the underlying socket separately.
    /// </summary>
    internal void ReleaseTransportOwnership() => Interlocked.Exchange(ref _transportReleased, 1);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _keysTaken, 1) == 0)
        {
            Keys.Read?.Dispose();
            Keys.Write?.Dispose();
        }

        if (_ciphertextBuffer is not null)
        {
            if (_ownsCiphertextBuffer)
            {
                InboundBufferPool.Return(_ciphertextBuffer);
            }

            _ciphertextBuffer = null;
        }

        if (_plaintextBuffer is not null)
        {
            if (_ownsPlaintextBuffer)
            {
                ArrayPool<byte>.Shared.Return(_plaintextBuffer, clearArray: true);
            }

            _plaintextBuffer = null;
        }

        if (!LeaveTransportOpen && Interlocked.Exchange(ref _transportReleased, 1) == 0)
        {
            Transport.Dispose();
        }
    }
}
