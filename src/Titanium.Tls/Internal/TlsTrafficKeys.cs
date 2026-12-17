namespace Titanium.Tls;

/// <summary>
/// The read and write record protectors detached from a connected <see cref="TlsEngine"/>.
/// </summary>
internal readonly struct TlsTrafficKeys
{
    internal TlsTrafficKeys(TlsRecordProtector read, TlsRecordProtector write, bool isTls12, TlsAeadSuite suite)
    {
        Read = read;
        Write = write;
        IsTls12 = isTls12;
        Suite = suite;
    }

    /// <summary>Decrypts records from the peer.</summary>
    internal TlsRecordProtector Read { get; }

    /// <summary>Encrypts records to the peer.</summary>
    internal TlsRecordProtector Write { get; }

    /// <summary>True when the connection negotiated TLS 1.2.</summary>
    internal bool IsTls12 { get; }

    /// <summary>The AEAD suite the protectors were built for.</summary>
    internal TlsAeadSuite Suite { get; }
}
