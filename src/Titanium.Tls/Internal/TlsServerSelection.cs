using System;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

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
///     Each slot owns its own lock instead of the protector owning one for both. A resumed handshake unprotects a ticket
///     while a full one protects a new ticket, and both key ids are usually different, so a single lock made every
///     worker on a wide host queue behind every other worker's cipher call for no shared state. A protect and an
///     unprotect that land on the same slot still serialize, because <see cref="AesGcm"/> does not support concurrent
///     callers and a rotation retires the cipher another thread could be inside.
/// </para>
/// <para>
///     The lock order is always the rotation gate, then one slot lock: a rotation holds the rotation gate for its
///     whole run, and it takes the retired slot's lock to rebuild that key. Protect takes the rotation gate only when
///     the rotation window has elapsed, and never while holding a slot lock.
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

    /// <summary>Serializes rotations and disposal. Never taken while a slot lock is held.</summary>
    private readonly System.Threading.Lock _rotationGate = new();

    // _current is written under the rotation gate and read without a lock: a caller that reads the id it replaced
    // still names a live key, because the slot it left behind is only rebuilt two rotations later.
    private int _current;
    private long _born;
    private int _disposed;

    internal long UnixTimeSeconds { get; set; }

    /// <summary>
    ///     Called as a caller enters (<see langword="true" />) and leaves (<see langword="false" />) a slot's critical
    ///     section, from both <see cref="Protect" /> and <see cref="TryUnprotect" />. A test reads it to prove that a
    ///     protect and an unprotect on different keys are inside their slots at the same time — which the single
    ///     protector-wide lock the two used to share made impossible.
    /// </summary>
    internal Action<bool>? SlotHookForTest { get; set; }

    internal void ForceRotate()
    {
        lock (_rotationGate)
        {
            ThrowIfDisposed();
            RotateLocked(Now());
        }
    }

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        var ticket = new byte[TicketOverhead + plaintext.Length];
        long now = Now();
        if (Volatile.Read(ref _born) == 0 || now - Volatile.Read(ref _born) >= RotationSeconds)
        {
            EnsureRotationWindow(now);
        }

        int id = Volatile.Read(ref _current);
        KeySlot slot = _slots[id];
        lock (slot.Gate)
        {
            ThrowIfDisposed();
            SlotHookForTest?.Invoke(true);
            try
            {
                ticket[0] = (byte)id;
                RandomNumberGenerator.Fill(ticket.AsSpan(1, NonceLength));
                slot.Encrypt(ticket.AsSpan(1, NonceLength), plaintext,
                    ticket.AsSpan(HeaderLength, plaintext.Length), ticket.AsSpan(ticket.Length - TagLength));
            }
            finally
            {
                SlotHookForTest?.Invoke(false);
            }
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

        KeySlot slot = _slots[id];
        lock (slot.Gate)
        {
            // A dispose that lands while this caller was waiting for the slot is seen here rather than turning into a
            // call on a retired cipher.
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            SlotHookForTest?.Invoke(true);
            try
            {
                if (!slot.TryDecrypt(ticket.Slice(1, NonceLength), ticket.Slice(HeaderLength, plaintext),
                        ticket.Slice(ticket.Length - TagLength), destination[..plaintext]))
                {
                    return false;
                }
            }
            finally
            {
                SlotHookForTest?.Invoke(false);
            }
        }

        written = plaintext;
        return true;
    }

    public void Dispose()
    {
        lock (_rotationGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Volatile.Write(ref _disposed, 1);
            foreach (KeySlot slot in _slots)
            {
                lock (slot.Gate)
                {
                    slot.Dispose();
                }
            }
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

    private int Current => Volatile.Read(ref _current);

    /// <summary>
    /// Starts the rotation window on the first ticket, then rotates in place once the window has elapsed. The window
    /// starts at the first ticket rather than at construction, so an injected clock is the one the window is measured
    /// on and the object is not born 24 hours old because it outlived a wall clock.
    /// </summary>
    /// <param name="now">The clock reading taken by the caller.</param>
    private void EnsureRotationWindow(long now)
    {
        lock (_rotationGate)
        {
            ThrowIfDisposed();
            if (_born == 0)
            {
                Volatile.Write(ref _born, now);
                return;
            }

            if (now - Volatile.Read(ref _born) >= RotationSeconds)
            {
                RotateLocked(now);
            }
        }
    }

    /// <summary>
    /// Flips to the other key, retires the one it replaces, and rebuilds that slot's cipher. The caller holds the
    /// rotation gate, so no rotation races this one; the retired slot's own lock is what keeps its rebuild from landing
    /// inside a cipher call another thread is already making on it.
    /// </summary>
    /// <param name="now">The clock reading this rotation starts the next window from.</param>
    private void RotateLocked(long now)
    {
        int next = 1 - Volatile.Read(ref _current);
        KeySlot slot = _slots[next];
        lock (slot.Gate)
        {
            slot.Rotate();
        }

        Volatile.Write(ref _current, next);
        Volatile.Write(ref _born, now);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private long Now()
    {
        return UnixTimeSeconds > 0 ? UnixTimeSeconds : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>One live key and the cipher built over it, replaced only when the key rotates.</summary>
    /// <remarks>
    /// The slot owns the lock its cipher calls are made under. A retired slot is rebuilt rather than replaced, and the
    /// rebuild happens under the same lock, so a cipher is never disposed under a caller that is inside it.
    /// </remarks>
    private sealed class KeySlot : IDisposable
    {
        private readonly byte[] _key = new byte[KeyLength];
        private ManagedAesGcm? _managed;
        private AesGcm? _platform;
        private int _builds;
        private int _disposals;

        internal KeySlot()
        {
            RandomNumberGenerator.Fill(_key);
            Build();
        }

        /// <summary>The lock every encrypt, decrypt and rebuild of this slot's cipher is made under.</summary>
        internal Lock Gate { get; } = new();

        /// <summary>How many ciphers were built over this slot's key.</summary>
        internal int Builds => Volatile.Read(ref _builds);

        /// <summary>How many ciphers this slot disposed, on rotation or on <see cref="Dispose"/>.</summary>
        internal int Disposals => Volatile.Read(ref _disposals);
        internal bool IsManaged => Volatile.Read(ref _managed) is not null;

        /// <summary>Replaces the key with fresh randomness and builds the cipher over it. Caller holds <see cref="Gate"/>.</summary>
        internal void Rotate()
        {
            DisposeCipher();
            CryptographicOperations.ZeroMemory(_key);
            RandomNumberGenerator.Fill(_key);
            Build();
        }

        internal void Encrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag)
        {
            ManagedAesGcm? managed = Volatile.Read(ref _managed);
            if (managed is not null)
            {
                managed.Encrypt(nonce, plaintext, ciphertext, tag, default);
                return;
            }

            Volatile.Read(ref _platform)!.Encrypt(nonce, plaintext, ciphertext, tag);
        }

        internal bool TryDecrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext)
        {
            ManagedAesGcm? managed = Volatile.Read(ref _managed);
            if (managed is not null)
            {
                return managed.Decrypt(nonce, ciphertext, tag, plaintext, default);
            }

            try
            {
                Volatile.Read(ref _platform)!.Decrypt(nonce, ciphertext, tag, plaintext);
            }
            catch (CryptographicException)
            {
                return false;
            }

            return true;
        }

        /// <summary>Disposes the cipher and zeroes the key. Caller holds <see cref="Gate"/>.</summary>
        public void Dispose()
        {
            DisposeCipher();
            CryptographicOperations.ZeroMemory(_key);
        }

        private void DisposeCipher()
        {
            Interlocked.Increment(ref _disposals);
            Interlocked.Exchange(ref _managed, null)?.Dispose();
            Interlocked.Exchange(ref _platform, null)?.Dispose();
        }

        private void Build()
        {
            // The record path prefers the managed cipher and falls back to the platform one, so tickets do the same:
            // the managed cipher takes no per-call entry cost, and the platform one is built once per key, not per ticket.
            ManagedAesGcm? managed = ManagedAesGcm.TryCreate(_key);
            Volatile.Write(ref _managed, managed);
            Volatile.Write(ref _platform, managed is null ? new AesGcm(_key, TagLength) : null);
            Interlocked.Increment(ref _builds);
        }
    }
}
