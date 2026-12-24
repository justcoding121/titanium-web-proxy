using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Titanium.Tls;

namespace Titanium.Quic;

/// <summary>
/// AES-128-GCM encrypt through libcrypto EVP, without the platform wrapper. Off unless
/// <c>TITANIUM_OPENSSL_DIRECT_AESGCM</c> is 1, true, on or yes. A missing library or symbol falls back to the
/// managed cipher. FIPS mode stays on the platform cipher. Decrypt is not implemented here.
/// </summary>
internal sealed unsafe class OpenSslDirectAesGcm : IDisposable
{
    private const int CtrlAeadSetIvLen = 0x9;
    private const int CtrlAeadGetTag = 0x10;

    private static readonly string[] OnValues = ["1", "true", "on", "yes"];

    private static readonly object LoadGate = new();

    private static readonly bool EnvRequested = Requested();

    private static bool? _forced;

    private static bool? _forceUnavailable;

    private static int _loadState;

    private static nint _lib;

    private static delegate* unmanaged[Cdecl]<nint> _ctxNew;

    private static delegate* unmanaged[Cdecl]<nint, void> _ctxFree;

    private static delegate* unmanaged[Cdecl]<nint> _aes128Gcm;

    private static delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, byte*, int> _encryptInit;

    private static delegate* unmanaged[Cdecl]<nint, byte*, int*, byte*, int, int> _encryptUpdate;

    private static delegate* unmanaged[Cdecl]<nint, byte*, int*, int> _encryptFinal;

    private static delegate* unmanaged[Cdecl]<nint, int, int, byte*, int> _ctrl;

    private static long _sealCount;

    private nint _ctx;

    private bool _disposed;

    private OpenSslDirectAesGcm(nint ctx) => _ctx = ctx;

    /// <summary>True when a new protector may seal with the direct EVP path.</summary>
    internal static bool Enabled
    {
        get
        {
            if (FipsEnvironment.IsEnabled())
            {
                return false;
            }

            if (_forceUnavailable == true)
            {
                return false;
            }

            bool requested = _forced ?? EnvRequested;
            return requested && TryLoad();
        }
    }

    /// <summary>Successful direct seals since process start. Used to prove the path ran.</summary>
    internal static long SealCount => Volatile.Read(ref _sealCount);

    /// <summary>Test hook. Null restores the environment switch.</summary>
    internal static void UseForTest(bool? enabled) => _forced = enabled;

    /// <summary>Test hook. True pretends libcrypto is missing so the managed fallback can be checked.</summary>
    internal static void ForceUnavailableForTest(bool? unavailable) => _forceUnavailable = unavailable;

    /// <summary>Returns null when the switch, FIPS, the OS or libcrypto says not to use this path.</summary>
    internal static OpenSslDirectAesGcm? TryCreate(ReadOnlySpan<byte> key)
    {
        if (key.Length != 16 || !Enabled)
        {
            return null;
        }

        nint ctx = _ctxNew();
        if (ctx == 0)
        {
            return null;
        }

        Span<byte> keyCopy = stackalloc byte[16];
        key.CopyTo(keyCopy);
        try
        {
            fixed (byte* k = keyCopy)
            {
                if (_encryptInit(ctx, _aes128Gcm(), 0, null, null) != 1
                    || _ctrl(ctx, CtrlAeadSetIvLen, 12, null) != 1
                    || _encryptInit(ctx, 0, 0, k, null) != 1)
                {
                    _ctxFree(ctx);
                    return null;
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyCopy);
        }

        return new OpenSslDirectAesGcm(ctx);
    }

    /// <summary>
    /// Seals the plaintext spans into <paramref name="ciphertext"/> and writes the tag. Returns false and clears the
    /// outputs when any EVP call fails, so a caller never sends a packet with a bad tag.
    /// </summary>
    internal bool TryEncryptSpans(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<QuicPlaintextSpan> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> header)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (nonce.Length != 12 || tag.Length != 16)
        {
            Fail(ciphertext, tag);
            return false;
        }

        int total = 0;
        for (int i = 0; i < plaintext.Length; i++)
        {
            total += plaintext[i].Length;
        }

        if (ciphertext.Length < total)
        {
            Fail(ciphertext, tag);
            return false;
        }

        nint ctx = _ctx;
        int outl;
        fixed (byte* n = nonce)
        fixed (byte* a = header)
        fixed (byte* c = ciphertext)
        fixed (byte* t = tag)
        {
            if (_encryptInit(ctx, 0, 0, null, n) != 1)
            {
                Fail(ciphertext, tag);
                return false;
            }

            if (header.Length > 0 && _encryptUpdate(ctx, null, &outl, a, header.Length) != 1)
            {
                Fail(ciphertext, tag);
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
                    if (_encryptUpdate(ctx, c + at, &outl, p, span.Length) != 1 || outl != span.Length)
                    {
                        Fail(ciphertext, tag);
                        return false;
                    }
                }

                at += span.Length;
            }

            byte* dummy = stackalloc byte[16];
            int fin;
            if (_encryptFinal(ctx, dummy, &fin) != 1 || fin != 0)
            {
                Fail(ciphertext, tag);
                return false;
            }

            if (_ctrl(ctx, CtrlAeadGetTag, 16, t) != 1)
            {
                Fail(ciphertext, tag);
                return false;
            }
        }

        Interlocked.Increment(ref _sealCount);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        nint ctx = Interlocked.Exchange(ref _ctx, 0);
        if (ctx != 0)
        {
            _ctxFree(ctx);
        }
    }

    private static bool Requested()
    {
        string? value = Environment.GetEnvironmentVariable("TITANIUM_OPENSSL_DIRECT_AESGCM");
        if (value is null)
        {
            return false;
        }

        string trimmed = value.Trim();
        for (int i = 0; i < OnValues.Length; i++)
        {
            if (string.Equals(trimmed, OnValues[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryLoad()
    {
        int state = Volatile.Read(ref _loadState);
        if (state != 0)
        {
            return state > 0;
        }

        lock (LoadGate)
        {
            if (_loadState != 0)
            {
                return _loadState > 0;
            }

            if (!OperatingSystem.IsLinux())
            {
                _loadState = -1;
                return false;
            }

            if (!NativeLibrary.TryLoad("libcrypto.so.3", out nint lib))
            {
                _loadState = -1;
                return false;
            }

            try
            {
                _ctxNew = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(lib, "EVP_CIPHER_CTX_new");
                _ctxFree = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(lib, "EVP_CIPHER_CTX_free");
                _aes128Gcm = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(lib, "EVP_aes_128_gcm");
                _encryptInit = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, byte*, int>)NativeLibrary.GetExport(lib, "EVP_EncryptInit_ex");
                _encryptUpdate = (delegate* unmanaged[Cdecl]<nint, byte*, int*, byte*, int, int>)NativeLibrary.GetExport(lib, "EVP_EncryptUpdate");
                _encryptFinal = (delegate* unmanaged[Cdecl]<nint, byte*, int*, int>)NativeLibrary.GetExport(lib, "EVP_EncryptFinal_ex");
                _ctrl = (delegate* unmanaged[Cdecl]<nint, int, int, byte*, int>)NativeLibrary.GetExport(lib, "EVP_CIPHER_CTX_ctrl");
            }
            catch (EntryPointNotFoundException)
            {
                NativeLibrary.Free(lib);
                _loadState = -1;
                return false;
            }

            _lib = lib;
            _loadState = 1;
            GC.KeepAlive(_lib);
            return true;
        }
    }

    private static void Fail(Span<byte> ciphertext, Span<byte> tag)
    {
        CryptographicOperations.ZeroMemory(ciphertext);
        CryptographicOperations.ZeroMemory(tag);
    }
}
