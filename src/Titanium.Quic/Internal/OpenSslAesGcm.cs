using System;
using System.Runtime.CompilerServices;
using System.Runtime.ConstrainedExecution;
using System.Security.Cryptography;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
/// AES-128-GCM sealing for one packet-protection key. The EVP context is owned by this instance: created with the
/// key, used only to seal, and released on <see cref="Dispose"/> or by the handle finalizer. Receive opening stays
/// on the managed cipher. One thread may seal at a time. A native failure zeros the outputs, poisons this instance,
/// and never retries the same nonce.
/// </summary>
internal sealed unsafe class OpenSslAesGcm : IDisposable
{
    private const int MaxFastUpdateLength = 2048;

    private static int _liveContexts;

    private readonly EvpCipherCtxHandle _ctx;

    private int _busy;

    private int _disposed;

    private int _poisoned;

    private int _seals;

    private readonly byte[] _finalScratch = new byte[16];

    private OpenSslAesGcm(EvpCipherCtxHandle ctx) => _ctx = ctx;

    /// <summary>Successful seals on this instance. Written only while this seal owns the context.</summary>
    internal int Seals => _seals;

    /// <summary>EVP contexts that have been created and not yet freed.</summary>
    internal static int LiveContexts => Volatile.Read(ref _liveContexts);

    /// <summary>True when a native failure has stopped this instance from sealing again.</summary>
    internal bool Failed => Volatile.Read(ref _poisoned) != 0;

    /// <summary>Returns null when the library is unavailable or the key is not 16 bytes.</summary>
    internal static OpenSslAesGcm? TryCreate(ReadOnlySpan<byte> key)
    {
        if (key.Length != 16 || !OpenSslAesGcmLibrary.Available)
        {
            return null;
        }

        nint raw = OpenSslAesGcmLibrary.CtxNew();
        if (raw == 0)
        {
            OpenSslAesGcmLibrary.ClearErrorQueue();
            return null;
        }

        Interlocked.Increment(ref _liveContexts);
        var handle = new EvpCipherCtxHandle(raw);
        Span<byte> keyCopy = stackalloc byte[16];
        key.CopyTo(keyCopy);
        try
        {
            fixed (byte* k = keyCopy)
            {
                if (OpenSslAesGcmLibrary.EncryptInit(raw, OpenSslAesGcmLibrary.Aes128Gcm(), 0, null, null) != 1
                    || OpenSslAesGcmLibrary.Ctrl(raw, OpenSslAesGcmLibrary.CtrlAeadSetIvLen, 12, null) != 1
                    || OpenSslAesGcmLibrary.EncryptInit(raw, 0, 0, k, null) != 1)
                {
                    OpenSslAesGcmLibrary.ClearErrorQueue();
                    handle.Dispose();
                    return null;
                }
            }
        }
        catch (Exception)
        {
            OpenSslAesGcmLibrary.ClearErrorQueue();
            handle.Dispose();
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyCopy);
        }

        return new OpenSslAesGcm(handle);
    }

    /// <summary>
    /// Seals the plaintext spans into <paramref name="ciphertext"/> and writes the tag. Returns false and clears the
    /// outputs when any EVP call fails, so a caller never sends a packet with a bad tag. After a failure this
    /// instance stays poisoned: a later seal of the same packet number cannot reuse the nonce with new plaintext.
    /// </summary>
    internal bool TryEncryptSpans(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<QuicPlaintextSpan> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> header)
    {
        int total = 0;
        for (int i = 0; i < plaintext.Length; i++)
        {
            total += plaintext[i].Length;
        }

        return TryEncryptSpans(nonce, plaintext, total, ciphertext, tag, header);
    }

    internal bool TryEncryptSpans(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<QuicPlaintextSpan> plaintext,
        int plaintextLength,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> header)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Failed)
        {
            Fail(ciphertext, tag);
            return false;
        }

        if (nonce.Length != 12 || tag.Length != 16)
        {
            Poison(ciphertext, tag);
            return false;
        }

        if (ciphertext.Length < plaintextLength)
        {
            Poison(ciphertext, tag);
            return false;
        }

        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            Poison(ciphertext, tag);
            return false;
        }

        bool added = false;
        try
        {
            nint ctx = _ctx.AddRef();
            added = true;
            if (Volatile.Read(ref _disposed) != 0)
            {
                Fail(ciphertext, tag);
                return false;
            }

            return EncryptWithContext(ctx, nonce, plaintext, ciphertext, tag, header);
        }
        catch (Exception)
        {
            Poison(ciphertext, tag);
            return false;
        }
        finally
        {
            if (added)
            {
                _ctx.Release();
            }

            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>
    /// Acquires the context once for a batch of seals on the calling thread. Dispose releases the lease. Any conflicting
    /// seal from another thread still sees the busy flag and fails, and a later lease starts clean.
    /// </summary>
    internal EncryptBatch BeginEncryptBatch()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            throw new InvalidOperationException("OpenSslAesGcm is already sealing on another thread.");
        }

        bool added = false;
        try
        {
            nint ctx = _ctx.AddRef();
            added = true;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            return new EncryptBatch(this, ctx, added);
        }
        catch
        {
            if (added)
            {
                _ctx.Release();
            }

            Volatile.Write(ref _busy, 0);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal bool TryEncryptSpansLeased(
        nint ctx,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<QuicPlaintextSpan> plaintext,
        int plaintextLength,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> header)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            Fail(ciphertext, tag);
            return false;
        }

        if (Failed)
        {
            Fail(ciphertext, tag);
            return false;
        }

        if (nonce.Length != 12 || tag.Length != 16)
        {
            Poison(ciphertext, tag);
            return false;
        }

        if (ciphertext.Length < plaintextLength)
        {
            Poison(ciphertext, tag);
            return false;
        }

        try
        {
            return EncryptWithContext(ctx, nonce, plaintext, ciphertext, tag, header);
        }
        catch (Exception)
        {
            Poison(ciphertext, tag);
            return false;
        }
    }

    /// <summary>
    /// Seals one compact STREAM payload: STREAM headers already packed into <see cref="HeaderBuffer"/>, then the
    /// stream bytes named by the send buffer. Avoids building a span list for the 1-RTT compact path.
    /// </summary>
    internal readonly ref struct CompactEncryptInput
    {
        internal ReadOnlySpan<byte> Nonce { get; init; }
        internal byte[] HeaderBuffer { get; init; }
        internal int HeaderLength { get; init; }
        internal ulong StreamId { get; init; }
        internal QuicSendBuffer Send { get; init; }
        internal long Offset { get; init; }
        internal int PayloadLength { get; init; }
        internal Span<byte> Ciphertext { get; init; }
        internal Span<byte> Tag { get; init; }
        internal ReadOnlySpan<byte> Header { get; init; }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal bool TryEncryptCompactLeased(nint ctx, in CompactEncryptInput input)
    {
        int plaintextLength = input.HeaderLength + input.PayloadLength;
        if (Volatile.Read(ref _disposed) != 0 || Failed)
        {
            Fail(input.Ciphertext, input.Tag);
            return false;
        }

        if (input.Nonce.Length != 12 || input.Tag.Length != 16 || input.Ciphertext.Length < plaintextLength)
        {
            Poison(input.Ciphertext, input.Tag);
            return false;
        }

        try
        {
            return EncryptCompactWithContext(ctx, in input);
        }
        catch (Exception)
        {
            Poison(input.Ciphertext, input.Tag);
            return false;
        }
    }

    [SkipLocalsInit]
    private bool EncryptWithContext(
        nint ctx,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<QuicPlaintextSpan> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> header)
    {
        bool normal = OpenSslAesGcmLibrary.UseNormalPointersForTest;
        int outl;
        fixed (byte* n = nonce)
        fixed (byte* a = header)
        fixed (byte* c = ciphertext)
        fixed (byte* t = tag)
        fixed (byte* dummy = _finalScratch)
        {
            if (EncryptInitNonce(ctx, n, normal) != 1)
            {
                FailNative(ciphertext, tag);
                return false;
            }

            if (header.Length > 0 && EncryptUpdate(ctx, null, &outl, a, header.Length, normal) != 1)
            {
                FailNative(ciphertext, tag);
                return false;
            }

            int at = 0;
            for (int i = 0; i < plaintext.Length; i++)
            {
                ref readonly QuicPlaintextSpan span = ref plaintext[i];
                int length = span.Length;
                if (length == 0)
                {
                    continue;
                }

                fixed (byte* array = span.Array)
                {
                    if (EncryptUpdate(ctx, c + at, &outl, array + span.Offset, length, normal) != 1 || outl != length)
                    {
                        FailNative(ciphertext, tag);
                        return false;
                    }
                }

                at += length;
            }

            int fin;
            if (EncryptFinal(ctx, dummy, &fin, normal) != 1 || fin != 0)
            {
                FailNative(ciphertext, tag);
                return false;
            }

            if (CtrlGetTag(ctx, t, normal) != 1)
            {
                FailNative(ciphertext, tag);
                return false;
            }
        }

        _seals++;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private bool EncryptCompactWithContext(nint ctx, in CompactEncryptInput input)
    {
        bool normal = OpenSslAesGcmLibrary.UseNormalPointersForTest;
        int outl;
        // Compact 1-RTT packets stay under the fast-update ceiling, so the production path calls the
        // SuppressGCTransition pointers directly. SET_IVLEN is already fixed when the context is created.
        fixed (byte* n = input.Nonce)
        fixed (byte* a = input.Header)
        fixed (byte* headers = input.HeaderBuffer)
        fixed (byte* c = input.Ciphertext)
        fixed (byte* t = input.Tag)
        fixed (byte* dummy = _finalScratch)
        {
            if ((normal ? OpenSslAesGcmLibrary.EncryptInit(ctx, 0, 0, null, n) : OpenSslAesGcmLibrary.EncryptInitNonce(ctx, 0, 0, null, n)) != 1)
            {
                FailNative(input.Ciphertext, input.Tag);
                return false;
            }

            if (input.Header.Length > 0 && EncryptUpdate(ctx, null, &outl, a, input.Header.Length, normal) != 1)
            {
                FailNative(input.Ciphertext, input.Tag);
                return false;
            }

            if (!EncryptCompactPayload(ctx, in input, headers, c, normal))
            {
                FailNative(input.Ciphertext, input.Tag);
                return false;
            }

            int finished;
            int finalOk = normal
                ? OpenSslAesGcmLibrary.EncryptFinal(ctx, dummy, &finished)
                : OpenSslAesGcmLibrary.EncryptFinalFast(ctx, dummy, &finished);
            if (finalOk != 1 || finished != 0)
            {
                FailNative(input.Ciphertext, input.Tag);
                return false;
            }

            int tagOk = normal
                ? OpenSslAesGcmLibrary.Ctrl(ctx, OpenSslAesGcmLibrary.CtrlAeadGetTag, 16, t)
                : OpenSslAesGcmLibrary.CtrlFast(ctx, OpenSslAesGcmLibrary.CtrlAeadGetTag, 16, t);
            if (tagOk != 1)
            {
                FailNative(input.Ciphertext, input.Tag);
                return false;
            }
        }

        _seals++;
        return true;
    }

    private static bool EncryptCompactPayload(nint ctx, in CompactEncryptInput input, byte* headers, byte* c, bool normal)
    {
        int outl;
        int at = 0;
        int headerAt = 0;
        if (input.PayloadLength == 0)
        {
            return input.HeaderLength > 0
                && EncryptUpdate(ctx, c, &outl, headers, input.HeaderLength, normal) == 1
                && outl == input.HeaderLength;
        }

        long streamAt = input.Offset;
        int left = input.PayloadLength;
        while (left > 0)
        {
            int untilEnd = input.Send.PayloadView(streamAt, out byte[] array, out int blockOffset);
            int chunk = left < untilEnd ? left : untilEnd;
            if (chunk <= 0)
            {
                return false;
            }

            int frameHeader = QuicFrameWriter.StreamHeaderSize(input.StreamId, (ulong)streamAt, chunk);
            if (frameHeader <= 0 || headerAt + frameHeader > input.HeaderLength)
            {
                return false;
            }

            if (EncryptUpdate(ctx, c + at, &outl, headers + headerAt, frameHeader, normal) != 1 || outl != frameHeader)
            {
                return false;
            }

            at += frameHeader;
            headerAt += frameHeader;
            fixed (byte* payload = array)
            {
                if (EncryptUpdate(ctx, c + at, &outl, payload + blockOffset, chunk, normal) != 1 || outl != chunk)
                {
                    return false;
                }
            }

            at += chunk;
            streamAt += chunk;
            left -= chunk;
        }

        return true;
    }

    private void EndEncryptBatch(bool added)
    {
        try
        {
            if (added)
            {
                _ctx.Release();
            }
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    internal ref struct EncryptBatch
    {
        private OpenSslAesGcm? _owner;
        private nint _ctx;
        private bool _added;

        internal EncryptBatch(OpenSslAesGcm owner, nint ctx, bool added)
        {
            _owner = owner;
            _ctx = ctx;
            _added = added;
        }

        internal readonly bool IsFor(OpenSslAesGcm owner) => ReferenceEquals(_owner, owner);

        internal readonly bool TryEncryptSpans(
            ReadOnlySpan<byte> nonce,
            ReadOnlySpan<QuicPlaintextSpan> plaintext,
            int plaintextLength,
            Span<byte> ciphertext,
            Span<byte> tag,
            ReadOnlySpan<byte> header)
        {
            OpenSslAesGcm? owner = _owner;
            return owner is not null
                && owner.TryEncryptSpansLeased(_ctx, nonce, plaintext, plaintextLength, ciphertext, tag, header);
        }

        internal readonly bool TryEncryptCompact(in CompactEncryptInput input)
        {
            OpenSslAesGcm? owner = _owner;
            return owner is not null
                && owner.TryEncryptCompactLeased(_ctx, in input);
        }

        internal readonly bool IsActive => _owner is not null;

        public void Dispose()
        {
            OpenSslAesGcm? owner = _owner;
            if (owner is null)
            {
                return;
            }

            bool added = _added;
            _owner = null;
            _ctx = 0;
            _added = false;
            owner.EndEncryptBatch(added);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ctx.Dispose();
    }

    private void Poison(Span<byte> ciphertext, Span<byte> tag)
    {
        Volatile.Write(ref _poisoned, 1);
        Fail(ciphertext, tag);
    }

    private void FailNative(Span<byte> ciphertext, Span<byte> tag)
    {
        OpenSslAesGcmLibrary.ClearErrorQueue();
        Poison(ciphertext, tag);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EncryptInitNonce(nint ctx, byte* nonce, bool normal)
    {
        if (normal)
        {
            return OpenSslAesGcmLibrary.EncryptInit(ctx, 0, 0, null, nonce);
        }

        return OpenSslAesGcmLibrary.EncryptInitNonce(ctx, 0, 0, null, nonce);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EncryptUpdate(nint ctx, byte* output, int* outLength, byte* input, int length, bool normal)
    {
        if (normal || length > MaxFastUpdateLength)
        {
            return OpenSslAesGcmLibrary.EncryptUpdate(ctx, output, outLength, input, length);
        }

        return OpenSslAesGcmLibrary.EncryptUpdateFast(ctx, output, outLength, input, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EncryptFinal(nint ctx, byte* output, int* outLength, bool normal)
    {
        if (normal)
        {
            return OpenSslAesGcmLibrary.EncryptFinal(ctx, output, outLength);
        }

        return OpenSslAesGcmLibrary.EncryptFinalFast(ctx, output, outLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CtrlGetTag(nint ctx, byte* tag, bool normal)
    {
        if (normal)
        {
            return OpenSslAesGcmLibrary.Ctrl(ctx, OpenSslAesGcmLibrary.CtrlAeadGetTag, 16, tag);
        }

        return OpenSslAesGcmLibrary.CtrlFast(ctx, OpenSslAesGcmLibrary.CtrlAeadGetTag, 16, tag);
    }

    private static void Fail(Span<byte> ciphertext, Span<byte> tag)
    {
        CryptographicOperations.ZeroMemory(ciphertext);
        CryptographicOperations.ZeroMemory(tag);
    }

    /// <summary>
    /// Owns one <c>EVP_CIPHER_CTX</c> with an explicit reference count: the owner holds one reference and each
    /// in-flight seal adds one, so the finalizer and <see cref="Dispose"/> only free the native context after every
    /// lease has been released.
    /// </summary>
    private sealed class EvpCipherCtxHandle : CriticalFinalizerObject, IDisposable
    {
        private nint _ctx;
        private int _refs = 1;
        private int _ownerReleased;

        internal EvpCipherCtxHandle(nint ctx) => _ctx = ctx;

        ~EvpCipherCtxHandle() => ReleaseOwner();

        public void Dispose()
        {
            ReleaseOwner();
            GC.SuppressFinalize(this);
        }

        internal nint AddRef()
        {
            int refs = Volatile.Read(ref _refs);
            while (refs > 0)
            {
                int seen = Interlocked.CompareExchange(ref _refs, refs + 1, refs);
                if (seen == refs)
                {
                    return _ctx;
                }

                refs = seen;
            }

            throw new ObjectDisposedException(nameof(OpenSslAesGcm));
        }

        internal void Release()
        {
            if (Interlocked.Decrement(ref _refs) != 0)
            {
                return;
            }

            FreeContext();
        }

        private void ReleaseOwner()
        {
            if (Interlocked.Exchange(ref _ownerReleased, 1) != 0)
            {
                return;
            }

            Release();
        }

        private void FreeContext()
        {
            nint ctx = _ctx;
            _ctx = 0;
            if (ctx != 0 && OpenSslAesGcmLibrary.CtxFree != null)
            {
                OpenSslAesGcmLibrary.CtxFree(ctx);
            }

            Interlocked.Decrement(ref _liveContexts);
        }
    }
}
