using System.Security.Cryptography;

namespace Titanium.Tls;

internal sealed partial class TlsEngine
{
    /// <summary>
    /// Transfers the application traffic protectors to the caller and clears them from the engine so
    /// <see cref="Dispose"/> does not dispose them. Returns null when the connection is not in a
    /// detachable state (not connected, a key update is pending, or early data is still active).
    /// </summary>
    internal TlsTrafficKeys? DetachTraffic()
    {
        if (_disposed
            || State != TlsEngineState.Connected
            || _read is null
            || _write is null
            || _earlyRead is not null
            || _earlyWrite is not null
            || KeyUpdateResponseNeeded
            || SendKeyUpdate
            || WriteKeyUpdateDue)
        {
            return null;
        }

        TlsRecordProtector read = _read;
        TlsRecordProtector write = _write;
        _read = null;
        _write = null;
        if (!read.IsTls12)
        {
            HashAlgorithmName hash = _selectedCipher == 0 ? HashAlgorithmName.SHA256 : HashOf(_selectedCipher);
            SecretBuffer? readSecret = _role == TlsRole.Client ? _serverApplication : _clientApplication;
            SecretBuffer? writeSecret = _role == TlsRole.Client ? _clientApplication : _serverApplication;
            if (readSecret is not null)
            {
                read.AttachKeyUpdateState(readSecret.Span, hash);
            }

            if (writeSecret is not null)
            {
                write.AttachKeyUpdateState(writeSecret.Span, hash);
            }
        }

        return new TlsTrafficKeys(read, write, read.IsTls12, read.Suite);
    }

    /// <summary>
    /// Transfers the engine's buffered plaintext tail to the caller. Returns null when no plaintext
    /// is buffered; otherwise the returned array is the rented buffer and the caller owns it.
    /// </summary>
    internal byte[]? DetachPlaintext(out int offset, out int length)
    {
        offset = 0;
        length = 0;
        if (_plaintext is null || PlaintextAvailable == 0)
        {
            return null;
        }

        byte[] buffer = _plaintext;
        offset = _plaintextOffset;
        length = PlaintextAvailable;
        _plaintext = null;
        _plaintextLength = 0;
        _plaintextOffset = 0;
        return buffer;
    }
}
