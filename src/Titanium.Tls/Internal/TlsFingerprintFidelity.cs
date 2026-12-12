namespace Titanium.Tls;

/// <summary>How closely a ClientHello can follow a captured browser when a primitive is missing.</summary>
public enum TlsFingerprintFidelity
{
    /// <summary>The profile can offer the post-quantum hybrid group.</summary>
    Full,

    /// <summary>The profile omits the post-quantum hybrid group.</summary>
    ReducedNoPostQuantum = 1,

    /// <summary>The profile keeps AES-GCM, P-256, P-384, and the approved signature schemes.</summary>
    ReducedFipsPolicy = 2,
}

internal static class TlsFingerprint
{
    // Managed ML-KEM is always available. Asking the platform whether it is supported loads a native
    // key provider that stays in the process working set after the handshake.
    internal static TlsFingerprintFidelity Current => TlsFingerprintFidelity.Full;
}
