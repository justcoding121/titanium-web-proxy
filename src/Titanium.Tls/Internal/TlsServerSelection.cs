using System;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Titanium.Tls;

/// <summary>What the server callback returns after it has seen the ClientHello.</summary>
internal sealed class TlsServerSelection
{
    internal required X509Certificate2 Certificate { get; init; }

    internal string[]? ApplicationProtocols { get; init; }

    internal bool RequireApplicationProtocol { get; init; }

    internal bool RequestClientCertificate { get; init; }

    /// <summary>An empty client Certificate is <c>certificate_required</c> (116). Resumption is refused while a certificate is requested.</summary>
    internal bool RequireClientCertificate { get; init; }

    internal RemoteCertificateValidationCallback? ClientCertificateCallback { get; init; }

    internal X509Certificate2Collection? ClientTrustAnchors { get; init; }

    internal NamedGroup[]? Groups { get; init; }

    internal ushort[]? CipherSuites { get; init; }

    /// <summary>
    /// Orders the handshake by the list above rather than by what the client listed first. On by default:
    /// RFC 8446 section 4.1.3 leaves the choice to the server, and a server that prefers its own order keeps
    /// AES-128-GCM-SHA256 ahead of AES-256-GCM-SHA384 and ChaCha20 whatever order a client happens to send.
    /// A caller that sets <see cref="CipherSuites"/> is expressing its own order, which this honors as well.
    /// </summary>
    internal bool PreferServerCipherOrder { get; init; } = true;

    internal ITicketProtector? Tickets { get; init; }
}

/// <summary>The ClientHello the server callback is allowed to inspect.</summary>
internal sealed class TlsClientHelloInfo
{
    internal TlsClientHelloInfo(string? serverName, byte[] rawHello)
    {
        ServerName = serverName;
        RawHello = rawHello;
    }

    internal string? ServerName { get; }

    internal byte[] RawHello { get; }
}

/// <summary>Encrypts a session ticket. The default implementation rotates a key every 24 hours and still accepts the previous one.</summary>
internal interface ITicketProtector
{
    byte[] Protect(ReadOnlySpan<byte> plaintext);

    bool TryUnprotect(ReadOnlySpan<byte> ticket, Span<byte> destination, out int written);
}

/// <summary>In-memory AES-256-GCM tickets. Two keys are live: the current one and the one it replaced.</summary>
/// <remarks>
/// Each live key carries the cipher built over it, because a ticket is protected and unprotected on the handshake path: a
/// fresh <see cref="AesGcm"/> there imports the key into the platform library once per ticket, which costs more than the
/// resumption it enables. The cipher is built when the key is created and rebuilt only when that key rotates, and it
/// prefers <see cref="ManagedAesGcm"/> exactly as the record path does, falling back to a cached <see cref="AesGcm"/>.
/// <para>
/// The cipher call and the rotation share one lock. <see cref="AesGcm"/> does not support concurrent callers, and a
/// rotation retires a cipher that another thread could still be inside, so the lock is what keeps a retired key from
/// being disposed under a live call. The critical section is a single short ticket, orders of magnitude below the key
/// import it replaces.
/// </para>
/// </remarks>
internal sealed class MemoryTicketProtector : ITicketProtector, IDisposable
{
    private const int KeyCount = 2;
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;

    /// <summary>Key id byte followed by the nonce, the ciphertext and the tag.</summary>
    private const int HeaderLength = 1 + NonceLength;
    private const int TicketOverhead = HeaderLength + TagLength;
    private const long RotationSeconds = 24 * 60 * 60;

    private readonly KeySlot[] _slots = [new KeySlot(), new KeySlot()];
    private readonly System.Threading.Lock _gate = new();

    // _born and _disposed are guarded by the gate: every read and every write happens inside it. _current is written under
    // the gate and read outside it only by the internal test hooks below, after a test has quiesced its workers.
    private int _current;
    private long _born;
    private bool _disposed;

    internal long UnixTimeSeconds { get; set; }

    internal void ForceRotate()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RotateLocked();
        }
    }

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        var ticket = new byte[TicketOverhead + plaintext.Length];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long now = Now();
            if (_born == 0)
            {
                // The rotation window starts at the first ticket rather than at construction, so an injected clock is
                // the one the window is measured on; the object is not born 24 hours old because it outlived a wall clock.
                _born = now;
            }
            else if (now - _born >= RotationSeconds)
            {
                RotateLocked();
            }

            ticket[0] = (byte)_current;
            RandomNumberGenerator.Fill(ticket.AsSpan(1, NonceLength));
            _slots[_current].Encrypt(ticket.AsSpan(1, NonceLength), plaintext,
                ticket.AsSpan(HeaderLength, plaintext.Length), ticket.AsSpan(ticket.Length - TagLength));
        }

        return ticket;
    }

    public bool TryUnprotect(ReadOnlySpan<byte> ticket, Span<byte> destination, out int written)
    {
        written = 0;
        if (ticket.Length < TicketOverhead)
        {
            return false;
        }

        int id = ticket[0];
        if (id >= KeyCount)
        {
            return false;
        }

        int plaintext = ticket.Length - TicketOverhead;
        if (destination.Length < plaintext)
        {
            return false;
        }

        // The disposed check reads the flag under the same gate Dispose takes, so a dispose that lands between the
        // validation above and here is seen rather than turning into a call on a retired cipher.
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (!_slots[id].TryDecrypt(ticket.Slice(1, NonceLength), ticket.Slice(HeaderLength, plaintext),
                    ticket.Slice(ticket.Length - TagLength), destination[..plaintext]))
            {
                return false;
            }
        }

        written = plaintext;
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _slots[0].Dispose();
            _slots[1].Dispose();
        }
    }

    /// <summary>Number of ciphers built so far: one per key, rebuilt only when that key rotates.</summary>
    internal int CipherBuilds => _slots[0].Builds + _slots[1].Builds;

    /// <summary>Number of live ciphers disposed: one per rotation, plus the two on <see cref="Dispose"/>.</summary>
    internal int CipherDisposals => _slots[0].Disposals + _slots[1].Disposals;

    /// <summary>True when the current key is protected by the managed cipher rather than the platform one.</summary>
    internal bool CurrentCipherIsManaged => _slots[Current].IsManaged;

    /// <summary>True when the key the current one replaced is protected by the managed cipher.</summary>
    internal bool PreviousCipherIsManaged => _slots[1 - Current].IsManaged;

    private int Current => _current;

    /// <summary>Flips to the other key, retires the one it replaces, and rebuilds that slot's cipher. Caller holds the gate.</summary>
    private void RotateLocked()
    {
        int next = 1 - _current;
        _slots[next].Rotate();
        _current = next;
        _born = Now();
    }

    private long Now()
    {
        return UnixTimeSeconds > 0 ? UnixTimeSeconds : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>One live key and the cipher built over it, replaced only when the key rotates.</summary>
    /// <remarks>
    /// Every member is called with <see cref="MemoryTicketProtector"/>'s gate held, so the slot holds no lock of its own and
    /// needs no disposed guard: a retired slot is replaced, never reached.
    /// </remarks>
    private sealed class KeySlot : IDisposable
    {
        private readonly byte[] _key = new byte[KeyLength];
        private ManagedAesGcm? _managed;
        private AesGcm? _platform;

        internal KeySlot()
        {
            RandomNumberGenerator.Fill(_key);
            Build();
        }

        /// <summary>How many ciphers were built over this slot's key.</summary>
        internal int Builds { get; private set; }

        /// <summary>How many ciphers this slot disposed, on rotation or on <see cref="Dispose"/>.</summary>
        internal int Disposals { get; private set; }

        internal bool IsManaged => _managed is not null;

        /// <summary>Replaces the key with fresh randomness and builds the cipher over it.</summary>
        internal void Rotate()
        {
            DisposeCipher();
            CryptographicOperations.ZeroMemory(_key);
            RandomNumberGenerator.Fill(_key);
            Build();
        }

        internal void Encrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag)
        {
            if (_managed is not null)
            {
                _managed.Encrypt(nonce, plaintext, ciphertext, tag, default);
                return;
            }

            _platform!.Encrypt(nonce, plaintext, ciphertext, tag);
        }

        internal bool TryDecrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext)
        {
            if (_managed is not null)
            {
                return _managed.Decrypt(nonce, ciphertext, tag, plaintext, default);
            }

            try
            {
                _platform!.Decrypt(nonce, ciphertext, tag, plaintext);
            }
            catch (CryptographicException)
            {
                return false;
            }

            return true;
        }

        public void Dispose()
        {
            DisposeCipher();
            CryptographicOperations.ZeroMemory(_key);
        }

        private void DisposeCipher()
        {
            Disposals++;
            _managed?.Dispose();
            _managed = null;
            _platform?.Dispose();
            _platform = null;
        }

        private void Build()
        {
            // The record path prefers the managed cipher and falls back to the platform one, so tickets do the same:
            // the managed cipher takes no per-call entry cost, and the platform one is built once per key, not per ticket.
            _managed = ManagedAesGcm.TryCreate(_key);
            _platform = _managed is null ? new AesGcm(_key, TagLength) : null;
            Builds++;
        }
    }
}
