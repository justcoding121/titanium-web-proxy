using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Titanium.Tls;

namespace Titanium.Quic;

/// <summary>
/// Loads the system libcrypto once and decides whether AES-128-GCM sealing may use EVP. The library is never
/// packaged. A missing file, a missing symbol, a version below 3, a failed self-test, FIPS mode, or
/// <c>TITANIUM_OPENSSL_AESGCM=0</c> leaves the managed cipher in place. Nothing here throws to the caller.
/// </summary>
internal static unsafe class OpenSslAesGcmLibrary
{
    internal const int CtrlAeadSetIvLen = 0x9;

    internal const int CtrlAeadGetTag = 0x10;

    private static readonly string[] OffValues = ["0", "false", "off", "no"];

    private static readonly Lock LoadGate = new();

    private static readonly byte[] SelfTestKey = new byte[16];

    private static readonly byte[] SelfTestNonce = new byte[12];

    private static readonly byte[] SelfTestTag =
    [
        0x58, 0xe2, 0xfc, 0xce, 0xfa, 0x7e, 0x30, 0x61, 0x36, 0x7f, 0x1d, 0x57, 0xa4, 0xe7, 0x45, 0x5a,
    ];

    private static IOpenSslLibraryLoader _loader = new NativeOpenSslLibraryLoader();

    private static bool? _forceOff;

    private static bool _failSelfTest;

    private static int _loadState;

    private static nint _lib;

    internal static delegate* unmanaged[Cdecl]<nint> CtxNew { get; set; }

    internal static delegate* unmanaged[Cdecl]<nint, void> CtxFree { get; set; }

    internal static delegate* unmanaged[Cdecl]<nint> Aes128Gcm { get; set; }

    internal static delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, byte*, int> EncryptInit { get; set; }

    internal static delegate* unmanaged[Cdecl]<nint, byte*, int*, byte*, int, int> EncryptUpdate { get; set; }

    internal static delegate* unmanaged[Cdecl]<nint, byte*, int*, int> EncryptFinal { get; set; }

    internal static delegate* unmanaged[Cdecl]<nint, int, int, byte*, int> Ctrl { get; set; }

    internal static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, nint, nint, byte*, byte*, int> EncryptInitNonce { get; set; }

    internal static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, byte*, int*, byte*, int, int> EncryptUpdateFast { get; set; }

    internal static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, byte*, int*, int> EncryptFinalFast { get; set; }

    internal static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, int, byte*, int> CtrlFast { get; set; }

    internal static delegate* unmanaged[Cdecl]<void> ErrorClear { get; set; }

    private static bool _useNormalPointersForTest;

    internal static bool UseNormalPointersForTest
    {
        get => _useNormalPointersForTest;
        set => _useNormalPointersForTest = value;
    }

    private static delegate* unmanaged[Cdecl]<uint> _versionNum;

    /// <summary>True when a new AES-128-GCM protector may seal through EVP.</summary>
    internal static bool Available
    {
        get
        {
            if (FipsEnvironment.IsEnabled())
            {
                return false;
            }

            if (_forceOff == true || SwitchTurnsOff())
            {
                return false;
            }

            return TryLoad();
        }
    }

    /// <summary>Test hook. True forces the managed cipher. Null restores the environment switch.</summary>
    internal static void ForceOffForTest(bool? off) => _forceOff = off;

    /// <summary>Test hook. Replaces the loader and forgets the previous decision.</summary>
    internal static void UseLoaderForTest(IOpenSslLibraryLoader? loader)
    {
        lock (LoadGate)
        {
            _loader = loader ?? new NativeOpenSslLibraryLoader();
            ResetLoadedState_NoLock();
        }
    }

    /// <summary>Test hook. The next load treats the known-answer check as failed.</summary>
    internal static void FailSelfTestForTest(bool fail) => _failSelfTest = fail;

    /// <summary>Clears every test hook and the cached load decision.</summary>
    internal static void ResetForTest()
    {
        _forceOff = null;
        _failSelfTest = false;
        UseNormalPointersForTest = false;
        UseLoaderForTest(null);
    }

    internal static void ClearErrorQueue()
    {
        if (ErrorClear != null)
        {
            ErrorClear();
        }
    }

    internal static bool TryLoad()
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

            try
            {
                return Load_NoLock();
            }
            catch (Exception)
            {
                FailLoad_NoLock();
                return false;
            }
        }
    }

    private static bool Load_NoLock()
    {
        // Production loads only on Linux, where libcrypto.so.3 is a system library. A test loader may run on
        // any OS so the missing-library, missing-symbol and wrong-version paths stay covered.
        if (!OperatingSystem.IsLinux() && _loader is NativeOpenSslLibraryLoader)
        {
            _loadState = -1;
            return false;
        }

        if (!_loader.TryLoad("libcrypto.so.3", out nint lib) || lib == 0)
        {
            _loadState = -1;
            return false;
        }

        if (!TryBind(lib))
        {
            _loader.Free(lib);
            _loadState = -1;
            return false;
        }

        uint version = _versionNum();
        if (version < 0x30000000u)
        {
            ClearExports();
            _loader.Free(lib);
            _loadState = -1;
            return false;
        }

        if (_failSelfTest || !SelfTest())
        {
            ClearExports();
            _loader.Free(lib);
            _loadState = -1;
            return false;
        }

        _lib = lib;
        _loadState = 1;
        return true;
    }

    private static bool TryBind(nint lib)
    {
        if (!TryExport(lib, "EVP_CIPHER_CTX_new", out nint ctxNew)
            || !TryExport(lib, "EVP_CIPHER_CTX_free", out nint ctxFree)
            || !TryExport(lib, "EVP_aes_128_gcm", out nint aes128Gcm)
            || !TryExport(lib, "EVP_EncryptInit_ex", out nint encryptInit)
            || !TryExport(lib, "EVP_EncryptUpdate", out nint encryptUpdate)
            || !TryExport(lib, "EVP_EncryptFinal_ex", out nint encryptFinal)
            || !TryExport(lib, "EVP_CIPHER_CTX_ctrl", out nint ctrl)
            || !TryExport(lib, "ERR_clear_error", out nint errorClear)
            || !TryExport(lib, "OpenSSL_version_num", out nint versionNum))
        {
            return false;
        }

        CtxNew = (delegate* unmanaged[Cdecl]<nint>)ctxNew;
        CtxFree = (delegate* unmanaged[Cdecl]<nint, void>)ctxFree;
        Aes128Gcm = (delegate* unmanaged[Cdecl]<nint>)aes128Gcm;
        EncryptInit = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, byte*, int>)encryptInit;
        EncryptUpdate = (delegate* unmanaged[Cdecl]<nint, byte*, int*, byte*, int, int>)encryptUpdate;
        EncryptFinal = (delegate* unmanaged[Cdecl]<nint, byte*, int*, int>)encryptFinal;
        Ctrl = (delegate* unmanaged[Cdecl]<nint, int, int, byte*, int>)ctrl;
        EncryptInitNonce = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, nint, nint, byte*, byte*, int>)encryptInit;
        EncryptUpdateFast = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, byte*, int*, byte*, int, int>)encryptUpdate;
        EncryptFinalFast = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, byte*, int*, int>)encryptFinal;
        CtrlFast = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, int, byte*, int>)ctrl;
        ErrorClear = (delegate* unmanaged[Cdecl]<void>)errorClear;
        _versionNum = (delegate* unmanaged[Cdecl]<uint>)versionNum;
        return true;
    }

    private static bool TryExport(nint lib, string name, out nint export) =>
        _loader.TryGetExport(lib, name, out export) && export != 0;

    private static bool SelfTest()
    {
        nint ctx = CtxNew();
        if (ctx == 0)
        {
            ClearErrorQueue();
            return false;
        }

        try
        {
            Span<byte> tag = stackalloc byte[16];
            fixed (byte* key = SelfTestKey)
            fixed (byte* nonce = SelfTestNonce)
            fixed (byte* tagPtr = tag)
            {
                if (EncryptInit(ctx, Aes128Gcm(), 0, null, null) != 1
                    || Ctrl(ctx, CtrlAeadSetIvLen, 12, null) != 1
                    || EncryptInit(ctx, 0, 0, key, nonce) != 1)
                {
                    ClearErrorQueue();
                    return false;
                }

                byte* dummy = stackalloc byte[16];
                int fin;
                if (EncryptFinal(ctx, dummy, &fin) != 1 || fin != 0)
                {
                    ClearErrorQueue();
                    return false;
                }

                if (Ctrl(ctx, CtrlAeadGetTag, 16, tagPtr) != 1)
                {
                    ClearErrorQueue();
                    return false;
                }
            }

            if (!CryptographicOperations.FixedTimeEquals(tag, SelfTestTag))
            {
                ClearErrorQueue();
                return false;
            }

            return true;
        }
        finally
        {
            CtxFree(ctx);
        }
    }

    private static bool SwitchTurnsOff()
    {
        string? value = Environment.GetEnvironmentVariable("TITANIUM_OPENSSL_AESGCM");
        if (value is null)
        {
            return false;
        }

        string trimmed = value.Trim();
        for (int i = 0; i < OffValues.Length; i++)
        {
            if (string.Equals(trimmed, OffValues[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void FailLoad_NoLock()
    {
        ClearExports();
        if (_lib != 0)
        {
            _loader.Free(_lib);
            _lib = 0;
        }

        _loadState = -1;
    }

    private static void ResetLoadedState_NoLock()
    {
        ClearExports();
        _lib = 0;
        _loadState = 0;
    }

    private static void ClearExports()
    {
        CtxNew = null;
        CtxFree = null;
        Aes128Gcm = null;
        EncryptInit = null;
        EncryptUpdate = null;
        EncryptFinal = null;
        Ctrl = null;
        EncryptInitNonce = null;
        EncryptUpdateFast = null;
        EncryptFinalFast = null;
        CtrlFast = null;
        ErrorClear = null;
        _versionNum = null;
    }
}

/// <summary>Loads a native library by a fixed name. Tests substitute a fake.</summary>
internal interface IOpenSslLibraryLoader
{
    bool TryLoad(string name, out nint handle);

    bool TryGetExport(nint handle, string name, out nint export);

    void Free(nint handle);
}

/// <summary>
/// Loads <c>libcrypto.so.3</c> from the system directory set only, never from the working directory.
/// </summary>
internal sealed class NativeOpenSslLibraryLoader : IOpenSslLibraryLoader
{
    public bool TryLoad(string name, out nint handle) =>
        NativeLibrary.TryLoad(name, typeof(OpenSslAesGcmLibrary).Assembly, DllImportSearchPath.System32, out handle);

    public bool TryGetExport(nint handle, string name, out nint export) =>
        NativeLibrary.TryGetExport(handle, name, out export);

    public void Free(nint handle)
    {
        if (handle != 0)
        {
            NativeLibrary.Free(handle);
        }
    }
}
