using System;
using System.Runtime.InteropServices;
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
    private static int _failNextSeal;

    private static long _sealCount;

    private static int _liveContexts;

    private readonly EvpCipherCtxHandle _ctx;

    private int _busy;

    private int _disposed;

    private int _poisoned;

    private OpenSslAesGcm(EvpCipherCtxHandle ctx) => _ctx = ctx;

    /// <summary>Successful EVP seals since process start. Used to prove the path ran.</summary>
    internal static long SealCount => Volatile.Read(ref _sealCount);

    /// <summary>EVP contexts that have been created and not yet freed.</summary>
    internal static int LiveContexts => Volatile.Read(ref _liveContexts);

    /// <summary>True when a native failure has stopped this instance from sealing again.</summary>
    internal bool Failed => Volatile.Read(ref _poisoned) != 0;

    /// <summary>Test hook. The next seal fails as if an EVP call returned an error.</summary>
    internal static void FailNextSealForTest() => Interlocked.Exchange(ref _failNextSeal, 1);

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
                    handle.Dispose();
                    return null;
                }
            }
        }
        catch (Exception)
        {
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

        int total = 0;
        for (int i = 0; i < plaintext.Length; i++)
        {
            total += plaintext[i].Length;
        }

        if (ciphertext.Length < total)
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
            _ctx.DangerousAddRef(ref added);
            if (Volatile.Read(ref _disposed) != 0)
            {
                Fail(ciphertext, tag);
                return false;
            }

            if (Interlocked.Exchange(ref _failNextSeal, 0) != 0)
            {
                Poison(ciphertext, tag);
                return false;
            }

            nint ctx = _ctx.DangerousGetHandle();
            int outl;
            fixed (byte* n = nonce)
            fixed (byte* a = header)
            fixed (byte* c = ciphertext)
            fixed (byte* t = tag)
            {
                if (OpenSslAesGcmLibrary.EncryptInit(ctx, 0, 0, null, n) != 1)
                {
                    Poison(ciphertext, tag);
                    return false;
                }

                if (header.Length > 0 && OpenSslAesGcmLibrary.EncryptUpdate(ctx, null, &outl, a, header.Length) != 1)
                {
                    Poison(ciphertext, tag);
                    return false;
                }

                int at = 0;
                for (int i = 0; i < plaintext.Length; i++)
                {
                    ReadOnlySpan<byte> span = plaintext[i].AsSpan();
                    if (span.Length == 0)
                    {
                        continue;
                    }

                    fixed (byte* p = span)
                    {
                        if (OpenSslAesGcmLibrary.EncryptUpdate(ctx, c + at, &outl, p, span.Length) != 1 || outl != span.Length)
                        {
                            Poison(ciphertext, tag);
                            return false;
                        }
                    }

                    at += span.Length;
                }

                byte* dummy = stackalloc byte[16];
                int fin;
                if (OpenSslAesGcmLibrary.EncryptFinal(ctx, dummy, &fin) != 1 || fin != 0)
                {
                    Poison(ciphertext, tag);
                    return false;
                }

                if (OpenSslAesGcmLibrary.Ctrl(ctx, OpenSslAesGcmLibrary.CtrlAeadGetTag, 16, t) != 1)
                {
                    Poison(ciphertext, tag);
                    return false;
                }
            }

            Interlocked.Increment(ref _sealCount);
            return true;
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
                _ctx.DangerousRelease();
            }

            Volatile.Write(ref _busy, 0);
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

    private static void Fail(Span<byte> ciphertext, Span<byte> tag)
    {
        CryptographicOperations.ZeroMemory(ciphertext);
        CryptographicOperations.ZeroMemory(tag);
    }

    /// <summary>Owns one <c>EVP_CIPHER_CTX</c>. The finalizer frees a context whose owner was not disposed.</summary>
    private sealed class EvpCipherCtxHandle : SafeHandle
    {
        internal EvpCipherCtxHandle(nint ctx)
            : base(IntPtr.Zero, ownsHandle: true)
        {
            SetHandle(ctx);
        }

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            nint ctx = handle;
            handle = IntPtr.Zero;
            if (ctx != 0 && OpenSslAesGcmLibrary.CtxFree != null)
            {
                OpenSslAesGcmLibrary.CtxFree(ctx);
            }

            Interlocked.Decrement(ref _liveContexts);
            return true;
        }
    }
}
